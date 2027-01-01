using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;

namespace Boekhouding.Api;

/// <summary>HTTP surface: /api/v1, problem+json errors, cookie sessions with CSRF, workspace-scoped routes.</summary>
public static class Api
{
    public static readonly JsonSerializerOptions JsonOptions = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.PropertyNameCaseInsensitive = true;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        if (!o.Converters.Any(c => c is DecimalAsStringConverter)) { o.Converters.Add(new DecimalAsStringConverter()); o.Converters.Add(new DateTimeConverter()); }
        return o;
    }

    public const string SessionCookie = "bk_sid";
    const string SessionKey = "bk.session";
    const string CtxKey = "bk.ctx";

    static string Corr(HttpContext h) => (string)h.Items["bk.corr"]!;
    static SessionInfo? Session(HttpContext h) => h.Items[SessionKey] as SessionInfo;
    static Ctx C(HttpContext h) => (Ctx)h.Items[CtxKey]!;
    static string? Idem(HttpContext h) => h.Request.Headers["Idempotency-Key"].FirstOrDefault();
    static string? Q(HttpContext h, string k) => h.Request.Query[k].FirstOrDefault();
    static string? AsOf(HttpContext h) => Sales.IsDate(Q(h, "asOf")) ? Q(h, "asOf") : null;
    /// <summary>Wrap HttpContext-only handlers: otherwise the lambda binds as a RequestDelegate and its IResult is silently dropped.</summary>
    static Delegate H(Func<HttpContext, Task<IResult>> f) => f;
    static IResult J(object? o, int status = 200) => Results.Json(o, JsonOptions, statusCode: status);
    static IResult R(HttpContext h, Recorded r)
    {
        h.Response.Headers["Idempotent-Replayed"] = r.Replayed ? "true" : "false";
        return Results.Json(r.Body, JsonOptions, statusCode: r.Status);
    }

    /// <summary>What a session without two-step login may still do when it is required (D-SEC-1): set it up, or log out.</summary>
    static readonly HashSet<string> MfaSetupPaths = ["/api/v1/me", "/api/v1/auth/mfa", "/api/v1/auth/mfa/setup", "/api/v1/auth/mfa/enable", "/api/v1/auth/logout", "/api/v1/health"];

    /// <summary>
    /// Scripts, data and frames only from this origin. Inline styles stay allowed because Vue may render static template
    /// parts (with style attributes) as HTML; inline scripts are not allowed.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; " +
        "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

    /// <summary>Constant-time comparison, so the CSRF token cannot be guessed byte by byte from response times.</summary>
    static bool SameToken(string? given, string expected) =>
        given is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(expected));

    public static void UseApiMiddleware(this WebApplication app, Db db, bool secureCookies)
    {
        var mfaRequired = app.Configuration.GetValue("Auth:MfaRequired", true);
        app.Use(async (h, next) =>
        {
            var incoming = h.Request.Headers["X-Correlation-Id"].FirstOrDefault();
            var corr = incoming is { Length: >= 8 and <= 64 } && incoming.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_') ? incoming : Guid.NewGuid().ToString();
            h.Items["bk.corr"] = corr;
            h.Response.Headers["X-Correlation-Id"] = corr;
            h.Response.Headers["X-Content-Type-Options"] = "nosniff";
            h.Response.Headers["Referrer-Policy"] = "same-origin";
            h.Response.Headers["X-Frame-Options"] = "DENY";
            h.Response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
            h.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
            h.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            // Only over HTTPS (secure cookies): tells browsers to never use plain HTTP for this host again.
            if (secureCookies) h.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
            try
            {
                if (h.Request.Path.StartsWithSegments("/api"))
                {
                    h.Response.Headers["Cache-Control"] = "no-store";
                    var session = await Identity.SessionFor(db, h.Request.Cookies[SessionCookie]);
                    h.Items[SessionKey] = session;
                    var unsafeMethod = !HttpMethods.IsGet(h.Request.Method) && !HttpMethods.IsHead(h.Request.Method) && !HttpMethods.IsOptions(h.Request.Method);
                    var open = h.Request.Path == "/api/v1/auth/login" || h.Request.Path == "/api/v1/auth/signup" || h.Request.Path == "/api/v1/auth/mfa/verify"
                        || h.Request.Path == "/api/v1/invitations/accept" || h.Request.Path == "/api/v1/auth/password/forgot"
                        || h.Request.Path == "/api/v1/auth/password/reset";
                    if (unsafeMethod && !open)
                    {
                        if (session is null) throw new AppError(401, "UNAUTHENTICATED", "Log opnieuw in.");
                        if (!SameToken(h.Request.Headers["X-CSRF-Token"].FirstOrDefault(), session.CsrfToken)) throw new AppError(403, "CSRF", "Ongeldige sessie-token. Vernieuw de pagina.");
                    }
                    if (mfaRequired && session is { MfaEnabled: false } && !open && !MfaSetupPaths.Contains(h.Request.Path.Value ?? ""))
                        throw new AppError(403, "MFA_SETUP_REQUIRED", "Stel eerst inloggen in twee stappen in. Dat is verplicht voor iedereen.");
                }
                await next();
            }
            catch (Exception e)
            {
                var err = e switch
                {
                    AppError a => a,
                    BadHttpRequestException b when b.StatusCode == 413 => new AppError(413, "TOO_LARGE", "Het verzoek is te groot."),
                    BadHttpRequestException or JsonException => new AppError(400, "BAD_REQUEST", "Ongeldig verzoek."),
                    _ when AppError.FromDb(e) is { } m => m,
                    _ => null,
                };
                if (err is null)
                {
                    app.Logger.LogError("Unhandled {Type} {Message} correlation {Corr}", e.GetType().Name, e.Message, corr);
                    // Outside production, include the exception message to speed up diagnosis.
                    err = new AppError(500, "INTERNAL", "Er ging iets mis. Probeer het later opnieuw.", app.Environment.IsProduction() ? null : $"{e.GetType().Name}: {e.Message}");
                }
                if (h.Response.HasStarted) throw;
                h.Response.StatusCode = err.Status;
                h.Response.ContentType = "application/problem+json";
                await h.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    type = $"about:blank#{err.Code}", title = err.Message, status = err.Status, code = err.Code, detail = err.Details, correlationId = corr,
                }, JsonOptions));
            }
        });
    }

    public static void MapApi(this WebApplication app, Db db, bool secureCookies)
    {
        var api = app.MapGroup("/api/v1");
        var mfaRequired = app.Configuration.GetValue("Auth:MfaRequired", true);

        var limits = ThrottleOptions.From(app.Configuration);
        // Invitation-only (owner decision 2026-12-12): open sign-up only where Auth:OpenSignup is set (local experiments, tests).
        var openSignup = app.Configuration.GetValue("Auth:OpenSignup", false);
        api.MapPost("/auth/signup", async (HttpContext h, SignupInput body) =>
        {
            if (!openSignup) throw new AppError(403, "SIGNUP_BY_INVITATION", "Een account maken kan alleen met een uitnodiging.");
            return J(await Identity.Signup(db, body, Corr(h)), 201);
        });
        var mailQueue = app.Services.GetRequiredService<MailQueue>();
        // The link in the e-mail uses App:BaseUrl; only in Development may it fall back to the request's own address,
        // because a Host header is chosen by the client (a forged one would send the reset link to an attacker's site).
        var baseUrl = app.Configuration["App:BaseUrl"];
        api.MapPost("/auth/password/forgot", async (HttpContext h, ForgotPasswordInput body) =>
        {
            var link = baseUrl is { Length: > 0 } ? baseUrl : app.Environment.IsDevelopment() ? $"{h.Request.Scheme}://{h.Request.Host}" : null;
            if (link is null) app.Logger.LogWarning("Password reset requested but App:BaseUrl is not set; no e-mail sent.");
            else await PasswordReset.Request(db, mailQueue, limits, body.Email, Ip(h), link);
            return J(PasswordReset.Accepted, 202);
        });
        api.MapPost("/auth/password/reset", async (ResetPasswordInput body) => J(await PasswordReset.Reset(db, body)));
        api.MapGet("/invitations/{token}", async (string token) => J(await Invitations.Lookup(db, token)));
        api.MapPost("/invitations/accept", async (HttpContext h, AcceptInvitationInput body) => J(await Invitations.Accept(db, body, Corr(h)), 201));
        static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();
        var mfaProtector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Boekhouding.Mfa.v1");
        void SetSession(HttpContext h, string token) => h.Response.Cookies.Append(SessionCookie, token, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = secureCookies, Path = "/", MaxAge = Identity.SessionTtl,
        });
        api.MapPost("/auth/login", async (HttpContext h, LoginInput body) =>
        {
            var s = await Identity.Login(db, body.Email, body.Password, Ip(h), limits);
            if (s.MfaChallenge is not null) return J(new { mfaRequired = true, challengeToken = s.MfaChallenge });
            SetSession(h, s.Token!);
            // Required but not set up yet: this session can only set it up (see UseApiMiddleware).
            return J(new { userId = s.UserId, csrfToken = s.Csrf, mfaSetupRequired = mfaRequired });
        });
        api.MapPost("/auth/mfa/verify", async (HttpContext h, MfaVerifyInput body) =>
        {
            var userId = await Mfa.VerifyChallenge(db, mfaProtector, body, Ip(h), limits);
            var (token, csrf) = await Identity.NewSession(db, userId);
            SetSession(h, token);
            return J(new { userId, csrfToken = csrf });
        });
        SessionInfo Me(HttpContext h) => Session(h) ?? throw new AppError(401, "UNAUTHENTICATED", "Niet ingelogd.");
        api.MapGet("/auth/mfa", H(async (HttpContext h) => J(await Mfa.Status(db, Me(h).UserId, mfaRequired))));
        api.MapPost("/auth/mfa/setup", H(async (HttpContext h) => { var me = Me(h); return J(await Mfa.Setup(db, mfaProtector, me.UserId, me.Email)); }));
        // Enabling or resetting two-step login ends the user's other sessions: a session opened with the password alone
        // (before MFA was set up) must not become a full session, and a lost phone must not keep old sessions alive.
        api.MapPost("/auth/mfa/enable", async (HttpContext h, MfaCodeInput body) =>
        {
            var me = Me(h);
            var result = await Mfa.Enable(db, mfaProtector, me.UserId, body.Code);
            await Identity.EndOtherSessions(db, me.UserId, h.Request.Cookies[SessionCookie]);
            return J(result);
        });
        api.MapPost("/auth/mfa/disable", async (HttpContext h, MfaDisableInput body) =>
        {
            var me = Me(h);
            var result = await Mfa.Disable(db, mfaProtector, me.UserId, body, mfaRequired, limits);
            await Identity.EndOtherSessions(db, me.UserId, h.Request.Cookies[SessionCookie]);
            return J(result);
        });
        api.MapPost("/auth/password/change", async (HttpContext h, ChangePasswordInput body) =>
            J(await PasswordReset.Change(db, Me(h).UserId, h.Request.Cookies[SessionCookie], body, limits)));
        api.MapPost("/auth/logout", H(async (HttpContext h) =>
        {
            await Identity.Logout(db, h.Request.Cookies[SessionCookie]);
            h.Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/" });
            return J(new { ok = true });
        }));
        api.MapGet("/me", H(async (HttpContext h) =>
        {
            var s = Session(h) ?? throw new AppError(401, "UNAUTHENTICATED", "Niet ingelogd.");
            return J(new { userId = s.UserId, email = s.Email, displayName = s.DisplayName, csrfToken = s.CsrfToken, mfaRequired, mfaEnabled = s.MfaEnabled,
                mfaSetupRequired = mfaRequired && !s.MfaEnabled, workspaces = await Identity.MyWorkspaces(db, s.UserId) });
        }));
        api.MapGet("/meta", () => J(new { openSignup, vatTreatments = Vat.Treatments.Values, bankCsvHeader = string.Join(';', BankCsv.Header), openingItemsCsvHeader = string.Join(';', OpeningItemsCsv.Header) }));
        api.MapGet("/health", async () => { await using var c = await db.OpenAsync(); return J(new { ok = true }); });

        var ws = api.MapGroup("/workspaces/{workspaceId:guid}").AddEndpointFilter(async (fc, next) =>
        {
            var h = fc.HttpContext;
            var s = Session(h) ?? throw new AppError(401, "UNAUTHENTICATED", "Log opnieuw in.");
            var wsId = Guid.Parse((string)h.Request.RouteValues["workspaceId"]!);
            // Not a member: answer 404 so workspace ids cannot be probed.
            var role = await Identity.MembershipRole(db, wsId, s.UserId) ?? throw AppError.NotFound("Administratie niet gevonden");
            h.Items[CtxKey] = new Ctx(db.ForWorkspace(wsId), s.UserId, wsId, role, Corr(h));
            return await next(fc);
        });

        ws.MapGet("/", H(async (HttpContext h) => J(await Identity.GetWorkspace(C(h)))));
        ws.MapGet("/members", H(async (HttpContext h) => J(await Identity.ListMembers(C(h)))));
        ws.MapPost("/members", async (HttpContext h, MemberInput b) => J(await Identity.Grant(C(h), b.Email, b.Role)));
        ws.MapDelete("/members/{userId:guid}", async (HttpContext h, Guid userId) => J(await Identity.Revoke(C(h), userId)));
        ws.MapPost("/members/{userId:guid}/mfa-reset", async (HttpContext h, Guid userId, ReasonInput b) => J(await Identity.ResetMemberMfa(C(h), userId, b.Reason)));
        ws.MapGet("/invitations", H(async (HttpContext h) => J(await Invitations.List(C(h)))));
        ws.MapPost("/invitations", async (HttpContext h, InvitationInput b) => J(await Invitations.InviteMember(C(h), b), 201));
        ws.MapDelete("/invitations/{id:guid}", async (HttpContext h, Guid id) => J(await Invitations.Withdraw(C(h), id)));

        ws.MapGet("/accounts", H(async (HttpContext h) => J(await Ledger.ListAccounts(C(h)))));
        ws.MapPost("/accounts", async (HttpContext h, AccountInput b) => J(await Accounts.Create(C(h), b), 201));
        ws.MapPost("/accounts/{code}/rgs", async (HttpContext h, string code, AccountRgsInput b) => J(await Accounts.SetRgsCode(C(h), code, b)));
        ws.MapPatch("/accounts/{id:guid}", async (HttpContext h, Guid id, AccountPatch b) => J(await Accounts.Update(C(h), id, b)));
        ws.MapGet("/products", H(async (HttpContext h) => J(await Products.List(C(h)))));
        ws.MapPost("/products", async (HttpContext h, ProductInput b) => J(await Products.Create(C(h), b), 201));
        ws.MapPut("/products/{id:guid}", async (HttpContext h, Guid id, ProductInput b) => J(await Products.Update(C(h), id, b)));
        ws.MapDelete("/products/{id:guid}", async (HttpContext h, Guid id) => J(await Products.Delete(C(h), id)));
        ws.MapGet("/cost-centres", H(async (HttpContext h) => J(await CostCentres.List(C(h)))));
        ws.MapPost("/cost-centres", async (HttpContext h, CostCentreInput b) => J(await CostCentres.Create(C(h), b), 201));
        ws.MapPatch("/cost-centres/{id:guid}", async (HttpContext h, Guid id, CostCentrePatch b) => J(await CostCentres.Update(C(h), id, b)));
        ws.MapGet("/periods", H(async (HttpContext h) => J(await Ledger.ListPeriods(C(h)))));
        ws.MapPost("/fiscal-years", async (HttpContext h, YearInput b) => J(await Ledger.CreateYear(C(h), b.Year)));
        ws.MapGet("/vat-returns", H(async (HttpContext h) => J(await VatReturns.List(C(h)))));
        ws.MapGet("/vat-returns/preview", H(async (HttpContext h) => J(await VatReturns.Preview(C(h), Q(h, "from"), Q(h, "to")))));
        ws.MapPost("/vat-returns", async (HttpContext h, VatReturnInput b) => R(h, await VatReturns.File(C(h), b, Idem(h))));
        ws.MapGet("/vat-corrections", H(async (HttpContext h) => J(await VatCorrections.List(C(h)))));
        ws.MapPost("/vat-returns/{id:guid}/supplements", async (HttpContext h, Guid id, VatSupplementInput b) => R(h, await VatCorrections.FileSupplement(C(h), id, b, Idem(h))));
        ws.MapPost("/vat-supplements/{id:guid}/undo", async (HttpContext h, Guid id, VatReturnUndoInput b) => R(h, await VatCorrections.UndoSupplement(C(h), id, b, Idem(h))));
        ws.MapPost("/vat-returns/{id:guid}/undo", async (HttpContext h, Guid id, VatReturnUndoInput b) => R(h, await VatReturns.Undo(C(h), id, b, Idem(h))));
        ws.MapGet("/fiscal-years", H(async (HttpContext h) => J(await YearEnd.List(C(h)))));
        ws.MapGet("/fiscal-years/{year:int}/close", async (HttpContext h, int year) => J(await YearEnd.Preview(C(h), year)));
        ws.MapPost("/fiscal-years/{year:int}/close", async (HttpContext h, int year) => R(h, await YearEnd.Close(C(h), year, Idem(h))));
        ws.MapPost("/fiscal-years/{year:int}/result-to-equity", async (HttpContext h, int year) => R(h, await YearResult.Move(C(h), year, Idem(h))));
        ws.MapPost("/fiscal-years/{year:int}/reopen", async (HttpContext h, int year, YearReopenInput b) => J(await YearEnd.Reopen(C(h), year, b.Reason)));
        ws.MapGet("/retention", H(async (HttpContext h) => J(await Retention.Overview(C(h)))));
        ws.MapPost("/retention/hold", async (HttpContext h, RetentionHoldInput b) => J(await Retention.SetHold(C(h), b)));
        ws.MapPost("/purchase-bills/{id:guid}/retention", async (HttpContext h, Guid id, BillRetentionInput b) => J(await Retention.SetBillYears(C(h), id, b)));
        ws.MapPost("/accounts/{code}/retention", async (HttpContext h, string code, AccountRetentionInput b) => J(await Retention.SetAccountYears(C(h), code, b)));
        ws.MapPost("/periods/{periodId:guid}/status", async (HttpContext h, Guid periodId, PeriodStatusInput b) => J(await Ledger.SetPeriodStatus(C(h), periodId, b.Status ?? "", b.Reason ?? "")));
        ws.MapPost("/opening-balance", async (HttpContext h, Ledger.OpeningInput b) =>
            J(await Ledger.PostOpeningBalance(C(h), b, Idem(h) ?? throw AppError.Invalid("Header Idempotency-Key ontbreekt."))));
        ws.MapGet("/journal-entries/{entryId:guid}", async (HttpContext h, Guid entryId) => J(await Ledger.GetEntry(C(h), entryId)));

        ws.MapGet("/customers", H(async (HttpContext h) => J(await Sales.ListParties(C(h), "customer"))));
        ws.MapPost("/customers", async (HttpContext h, PartyInput b) => J(await Sales.CreateParty(C(h), "customer", b), 201));
        ws.MapPatch("/customers/{id:guid}", async (HttpContext h, Guid id, PartyInput b) => J(await Sales.UpdateParty(C(h), "customer", id, b)));
        ws.MapPost("/customers/{id:guid}/erase", async (HttpContext h, Guid id) => J(await PartyErasure.Request(C(h), "customer", id), 202));
        ws.MapGet("/suppliers", H(async (HttpContext h) => J(await Sales.ListParties(C(h), "supplier"))));
        ws.MapPost("/suppliers", async (HttpContext h, PartyInput b) => J(await Sales.CreateParty(C(h), "supplier", b), 201));
        ws.MapPatch("/suppliers/{id:guid}", async (HttpContext h, Guid id, PartyInput b) => J(await Sales.UpdateParty(C(h), "supplier", id, b)));
        ws.MapPost("/suppliers/{id:guid}/erase", async (HttpContext h, Guid id) => J(await PartyErasure.Request(C(h), "supplier", id), 202));

        ws.MapGet("/sales-invoices", H(async (HttpContext h) => J(await Sales.List(C(h), AsOf(h)))));
        ws.MapPost("/sales-invoices", async (HttpContext h, DraftInput b) => J(await Sales.CreateDraft(C(h), b), 201));
        ws.MapGet("/sales-invoices/{id:guid}", async (HttpContext h, Guid id) => J(await Sales.Get(C(h), id, AsOf(h))));
        static int ExpectedVersion(HttpContext h) => int.TryParse(h.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"'), out var v) && v >= 1
            ? v : throw new AppError(428, "PRECONDITION_REQUIRED", "Header If-Match (versie) ontbreekt.");
        ws.MapPut("/sales-invoices/{id:guid}", async (HttpContext h, Guid id, DraftInput b) => J(await Sales.UpdateDraft(C(h), id, ExpectedVersion(h), b)));
        ws.MapDelete("/sales-invoices/{id:guid}", async (HttpContext h, Guid id) => J(await Sales.DeleteDraft(C(h), id, ExpectedVersion(h))));
        ws.MapPost("/sales-invoices/{id:guid}/copy", async (HttpContext h, Guid id) =>
        {
            var b = h.Request.HasJsonContentType() && (h.Request.ContentLength is null or > 0)
                ? await h.Request.ReadFromJsonAsync<CopyDraftInput>(JsonOptions)
                : null;
            return R(h, await Sales.CopyDraft(C(h), id, b, Idem(h)));
        });
        ws.MapPost("/sales-invoices/{id:guid}/issue", async (HttpContext h, Guid id) => R(h, await Sales.Issue(C(h), id, Idem(h))));
        ws.MapPost("/sales-invoices/{id:guid}/credit", async (HttpContext h, Guid id, CreditInput b) => R(h, await Sales.Credit(C(h), id, b, Idem(h))));
        ws.MapPost("/sales-invoices/{id:guid}/email", async (HttpContext h, Guid id, InvoiceEmailInput b, IMailer mailer) => R(h, await InvoiceMail.Send(C(h), id, b, mailer.Enabled, Idem(h))));
        ws.MapPost("/sales-invoices/{id:guid}/reminder", async (HttpContext h, Guid id, ReminderInput b, IMailer mailer) => R(h, await InvoiceMail.Remind(C(h), id, b, mailer.Enabled, Idem(h))));
        ws.MapPut("/invoice-reply-to", async (HttpContext h, InvoiceReplyToInput b) => J(await InvoiceMail.SetReplyTo(C(h), b)));
        ws.MapGet("/sales-invoices/{id:guid}/pdf", async (HttpContext h, Guid id) =>
        {
            var d = await Sales.GetPdf(C(h), id);
            h.Response.Headers["X-Content-Sha256"] = d.Sha256;
            h.Response.Headers.ContentDisposition = $"inline; filename=\"{d.FileName}\"";
            return Results.Bytes(d.Content, "application/pdf");
        });

        ws.MapGet("/recurring-invoices", H(async (HttpContext h) => J(await RecurringInvoices.List(C(h)))));
        ws.MapPost("/recurring-invoices", async (HttpContext h, RecurringInput b) => R(h, await RecurringInvoices.Create(C(h), b, Idem(h))));
        ws.MapPost("/recurring-invoices/{id:guid}/pause", async (HttpContext h, Guid id) => J(await RecurringInvoices.SetStatus(C(h), id, "paused")));
        ws.MapPost("/recurring-invoices/{id:guid}/resume", async (HttpContext h, Guid id) => J(await RecurringInvoices.SetStatus(C(h), id, "active")));
        ws.MapPost("/recurring-invoices/{id:guid}/stop", async (HttpContext h, Guid id) => J(await RecurringInvoices.SetStatus(C(h), id, "stopped")));

        ws.MapGet("/quotes", H(async (HttpContext h) => J(await Quotes.List(C(h)))));
        ws.MapPost("/quotes", async (HttpContext h, QuoteInput b) => J(await Quotes.Create(C(h), b), 201));
        ws.MapGet("/quotes/{id:guid}", async (HttpContext h, Guid id) => J(await Quotes.Get(C(h), id)));
        ws.MapPut("/quotes/{id:guid}", async (HttpContext h, Guid id, QuoteInput b) => J(await Quotes.Update(C(h), id, ExpectedVersion(h), b)));
        ws.MapDelete("/quotes/{id:guid}", async (HttpContext h, Guid id) => J(await Quotes.Delete(C(h), id, ExpectedVersion(h))));
        ws.MapPost("/quotes/{id:guid}/finalize", async (HttpContext h, Guid id) => R(h, await Quotes.Finalize(C(h), id, ExpectedVersion(h), Idem(h))));
        ws.MapPost("/quotes/{id:guid}/accept", async (HttpContext h, Guid id) => J(await Quotes.Decide(C(h), id, ExpectedVersion(h), accepted: true)));
        ws.MapPost("/quotes/{id:guid}/decline", async (HttpContext h, Guid id) => J(await Quotes.Decide(C(h), id, ExpectedVersion(h), accepted: false)));
        ws.MapPost("/quotes/{id:guid}/invoice", async (HttpContext h, Guid id) => R(h, await Quotes.ToInvoice(C(h), id, ExpectedVersion(h), Idem(h))));
        ws.MapPost("/quotes/{id:guid}/email", async (HttpContext h, Guid id, InvoiceEmailInput b, IMailer mailer) => R(h, await InvoiceMail.SendQuote(C(h), id, b, mailer.Enabled, Idem(h))));
        ws.MapGet("/quotes/{id:guid}/pdf", async (HttpContext h, Guid id) =>
        {
            var d = await Quotes.GetPdf(C(h), id);
            h.Response.Headers.ContentDisposition = $"inline; filename=\"{d.FileName}\"";
            return Results.Bytes(d.Content, "application/pdf");
        });

        ws.MapPost("/documents", async (HttpContext h, UploadInput b) => J(await Purchases.UploadReceipt(C(h), b), 201));
        ws.MapGet("/assets", H(async (HttpContext h) => J(await FixedAssets.List(C(h)))));
        ws.MapGet("/assets/allowance", H(async (HttpContext h) => J(await FixedAssets.Allowance(C(h), int.TryParse(Q(h, "year"), out var y) ? y : throw AppError.Invalid("Kies een jaar."), Q(h, "exclude")))));
        ws.MapPost("/assets/opening", async (HttpContext h, OpeningAssetInput b) => R(h, await FixedAssets.TakeOver(C(h), b, Idem(h))));
        ws.MapPost("/assets/{id:guid}/reverse-opening", async (HttpContext h, Guid id, ReverseInput b) => R(h, await FixedAssets.ReverseTakeOver(C(h), id, b, Idem(h))));
        ws.MapPost("/assets/depreciation", async (HttpContext h, DepreciateInput b) => R(h, await FixedAssets.Depreciate(C(h), b, Idem(h))));
        ws.MapPost("/assets/{billId:guid}/dispose", async (HttpContext h, Guid billId, DisposeInput b) => R(h, await FixedAssets.Dispose(C(h), billId, b, Idem(h))));
        ws.MapPost("/assets/{billId:guid}/reverse", async (HttpContext h, Guid billId, ReverseInput b) => R(h, await FixedAssets.ReverseLast(C(h), billId, b, Idem(h))));
        ws.MapGet("/cash-basis", H(async (HttpContext h) => J(await CashBasis.Get(C(h)))));
        ws.MapPost("/cash-basis", async (HttpContext h, CashBasisStartInput b) => J(await CashBasis.Start(C(h), b), 201));
        ws.MapPut("/cash-basis/{id:guid}", async (HttpContext h, Guid id, CashBasisEndInput b) => J(await CashBasis.End(C(h), id, b)));
        ws.MapDelete("/cash-basis/{id:guid}", async (HttpContext h, Guid id) => J(await CashBasis.Remove(C(h), id)));
        ws.MapGet("/kor", H(async (HttpContext h) => J(await SmallBusiness.Get(C(h)))));
        ws.MapPost("/kor", async (HttpContext h, KorStartInput b) => J(await SmallBusiness.Start(C(h), b), 201));
        ws.MapPut("/kor/{id:guid}", async (HttpContext h, Guid id, KorEndInput b) => J(await SmallBusiness.End(C(h), id, b)));
        ws.MapDelete("/kor/{id:guid}", async (HttpContext h, Guid id) => J(await SmallBusiness.Remove(C(h), id)));
        ws.MapPut("/logo", async (HttpContext h, UploadInput b) => J(await Branding.SetLogo(C(h), b)));
        ws.MapDelete("/logo", H(async (HttpContext h) => J(await Branding.RemoveLogo(C(h)))));
        ws.MapGet("/logo", H(async (HttpContext h) => await Branding.GetLogo(C(h)) is { } l
            ? Results.Bytes(l.Content, l.Mime)
            : throw AppError.NotFound("Er is geen logo ingesteld.")));
        ws.MapGet("/documents/{id:guid}", async (HttpContext h, Guid id) =>
        {
            var d = await Purchases.GetDocument(C(h), id);
            h.Response.Headers["X-Content-Sha256"] = d.Sha256;
            h.Response.Headers.ContentDisposition = $"attachment; filename=\"{d.FileName}\"";
            return Results.Bytes(d.Content, d.Mime);
        });
        ws.MapGet("/purchase-bills", H(async (HttpContext h) => J(await Payables.ListBills(C(h), Q(h, "asOf")))));
        ws.MapGet("/purchase-bills/{id:guid}", async (HttpContext h, Guid id) => J(await Payables.GetBill(C(h), id, Q(h, "asOf"))));
        ws.MapGet("/opening-items", H(async (HttpContext h) => J(await OpeningItems.Overview(C(h)))));
        ws.MapPost("/opening-items/customers", async (HttpContext h, OpeningCustomerItemInput b) => R(h, await OpeningItems.CreateCustomerItem(C(h), b, Idem(h))));
        ws.MapPost("/opening-items/suppliers", async (HttpContext h, OpeningSupplierItemInput b) => R(h, await OpeningItems.CreateSupplierItem(C(h), b, Idem(h))));
        ws.MapPost("/opening-items/import/preview", async (HttpContext h, OpeningImportInput b) => J(await OpeningItemsImport.Preview(C(h), b)));
        ws.MapPost("/opening-items/import", async (HttpContext h, OpeningImportInput b) => R(h, await OpeningItemsImport.Commit(C(h), b, Idem(h))));
        ws.MapPost("/refunds", async (HttpContext h, RefundInput b) => R(h, await Refunds.Refund(C(h), b, Idem(h))));
        ws.MapPost("/refunds/{id:guid}/reverse", async (HttpContext h, Guid id, ReverseInput b) => R(h, await Refunds.Reverse(C(h), id, b, Idem(h))));
        ws.MapPost("/purchase-bills/{id:guid}/reverse", async (HttpContext h, Guid id, ReverseInput b) => R(h, await Purchases.ReverseBill(C(h), id, b, Idem(h))));
        ws.MapPost("/bill-payments", async (HttpContext h, PayBillsInput b) => R(h, await Payables.Pay(C(h), b, Idem(h))));
        ws.MapPost("/bill-payments/{id:guid}/reverse", async (HttpContext h, Guid id, ReverseInput b) => R(h, await Payables.Reverse(C(h), id, b, Idem(h))));
        ws.MapPost("/purchase-bills", async (HttpContext h, BillInput b) => R(h, await Purchases.PostBill(C(h), b, Idem(h))));

        ws.MapGet("/bank-accounts", H(async (HttpContext h) => J(await Banking.ListAccounts(C(h)))));
        ws.MapGet("/bank-accounts/{id:guid}/reconciliation", async (HttpContext h, Guid id) => J(await Banking.Reconciliation(C(h), id)));
        ws.MapPost("/bank-imports", async (HttpContext h, PreviewInput b) => J(await Banking.Preview(C(h), b)));
        ws.MapPost("/bank-imports/{id:guid}/commit", async (HttpContext h, Guid id) => R(h, await Banking.Commit(C(h), id, Idem(h))));
        ws.MapGet("/bank-items", H(async (HttpContext h) => J(await Banking.ListItems(C(h), Guid.TryParse(Q(h, "bankAccountId"), out var g) ? g : null))));
        ws.MapGet("/bank-items/suggestions", H(async (HttpContext h) => J(await BankSuggestions.ForAccount(C(h), Guid.TryParse(Q(h, "bankAccountId"), out var g) ? g : null))));
        ws.MapGet("/bank-items/{id:guid}/suggestions", async (HttpContext h, Guid id) => J(await Banking.Suggest(C(h), id)));
        ws.MapPost("/bank-items/{id:guid}/resolve", async (HttpContext h, Guid id, ResolveInput b) => R(h, await Banking.Resolve(C(h), id, b.Decision, Idem(h))));
        ws.MapPost("/bank-bookings", async (HttpContext h, BankBookingInput b) => R(h, await BankBookings.Book(C(h), b, Idem(h))));
        ws.MapPost("/bank-bookings/{id:guid}/reverse", async (HttpContext h, Guid id, ReverseInput b) => R(h, await BankBookings.Reverse(C(h), id, b, Idem(h))));
        ws.MapPost("/bank-allocations", async (HttpContext h, AllocateInput b) => R(h, await Banking.Allocate(C(h), b, Idem(h))));
        ws.MapPost("/bank-allocations/{id:guid}/reverse", async (HttpContext h, Guid id, ReverseInput b) => R(h, await Banking.Reverse(C(h), id, b, Idem(h))));

        ws.MapGet("/reports/trial-balance", H(async (HttpContext h) => J(await Reporting.TrialBalance(C(h), Q(h, "from") ?? "", Q(h, "to") ?? ""))));
        ws.MapGet("/reports/profit-and-loss", H(async (HttpContext h) => J(await Reporting.ProfitAndLoss(C(h), Q(h, "from") ?? "", Q(h, "to") ?? "", Q(h, "costCentre")))));
        ws.MapGet("/reports/profit-and-loss-by-cost-centre", H(async (HttpContext h) => J(await Reporting.ProfitAndLossByCostCentre(C(h), Q(h, "from") ?? "", Q(h, "to") ?? ""))));
        ws.MapGet("/reports/balance-sheet", H(async (HttpContext h) => J(await Reporting.BalanceSheet(C(h), Q(h, "asOf") ?? ""))));
        ws.MapGet("/reports/equity", H(async (HttpContext h) => J(await EquityOverview.Get(C(h), Q(h, "from") ?? "", Q(h, "to") ?? ""))));
        ws.MapGet("/reports/receivables-ageing", H(async (HttpContext h) => J(await Reporting.ReceivablesAgeing(C(h), Q(h, "asOf") ?? ""))));
        ws.MapGet("/reports/payables-ageing", H(async (HttpContext h) => J(await Reporting.PayablesAgeing(C(h), Q(h, "asOf") ?? ""))));
        ws.MapGet("/reports/vat", H(async (HttpContext h) => J(await Reporting.VatOverview(C(h), Q(h, "from") ?? "", Q(h, "to") ?? ""))));
        ws.MapGet("/reports/general-ledger", H(async (HttpContext h) => J(await Reporting.GeneralLedger(C(h), Q(h, "from") ?? "", Q(h, "to") ?? "", Q(h, "account")))));
        ws.MapGet("/audit-events", H(async (HttpContext h) => J(await Reporting.AuditLog(C(h), int.TryParse(Q(h, "limit"), out var n) ? n : 200))));
        ws.MapPost("/exports", async (HttpContext h, ExportInput b) => J(await Reporting.AccountantExport(C(h), b.From, b.To)));

        app.Map("/api/{**rest}", () => { throw AppError.NotFound("Onbekend API-pad"); });
    }
}

public sealed record LoginInput(string? Email, string? Password);
public sealed record MemberInput(string? Email, string? Role);
public sealed record ReasonInput(string? Reason);
public sealed record YearInput(int Year);
public sealed record PeriodStatusInput(string? Status, string? Reason);
public sealed record ExportInput(string? From, string? To);
