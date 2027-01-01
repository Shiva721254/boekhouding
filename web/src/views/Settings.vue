<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, ApiError, datum, euro, session } from '../api';
import CashBasis from '../components/CashBasis.vue';
import SmallBusinessScheme from '../components/SmallBusinessScheme.vue';

const periods = ref<any[]>([]);
const audit = ref<any[]>([]);
const members = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const cc = ref({ code: '', name: '' });
const reason = ref('');
const msg = ref<{ kind: string; text: string } | null>(null);
const statusNl: Record<string, string> = { open: 'open', reviewed: 'gecontroleerd', locked: 'afgesloten' };

const years = ref<any[]>([]);
const year = ref<number | null>(null);
const preview = ref<any>(null);
const newYear = ref('');
const reopenReason = ref('');
const retention = ref<any>(null);
const accounts = ref<any[]>([]);
const holdReason = ref('');
const invitations = ref<any[]>([]);
const inv = ref({ email: '', role: 'bookkeeper' });
const inviteLink = ref('');
const roleNl: Record<string, string> = { owner: 'eigenaar', bookkeeper: 'boekhouder', viewer: 'meekijker' };
async function loadInvitations() { if (session.role === 'owner') invitations.value = await api('GET', '/invitations'); }
async function invite() {
  inviteLink.value = '';
  try {
    const r = await api('POST', '/invitations', inv.value);
    if (r.added) msg.value = { kind: 'ok', text: `${r.email} had al een account en heeft nu toegang als ${roleNl[r.role]}.` };
    else { inviteLink.value = location.origin + r.path; msg.value = { kind: 'ok', text: `Uitnodiging voor ${r.email} gemaakt. Stuur de link zelf door; hij werkt één keer, 7 dagen lang.` }; }
    inv.value.email = '';
    members.value = await api('GET', '/members');
    await loadInvitations();
  } catch (e) { fail(e); }
}
async function withdraw(id: string) {
  try { await api('DELETE', `/invitations/${id}`); inviteLink.value = ''; msg.value = { kind: 'ok', text: 'Uitnodiging ingetrokken.' }; await loadInvitations(); }
  catch (e) { fail(e); }
}
const hasLogo = ref(false);
const logoVersion = ref(0); // changes the preview URL after an upload, so the browser does not show the old image
const replyTo = ref<string | null>(null); // null until loaded: the form appears then, so a late answer never overwrites what is typed
async function loadLogo() { const w = await api('GET', '/'); hasLogo.value = w.has_logo; replyTo.value ??= w.invoice_reply_to; }
async function saveReplyTo() {
  try { const r = await api('PUT', '/invoice-reply-to', { replyTo: replyTo.value }); msg.value = { kind: 'ok', text: r.replyTo ? `Antwoorden van klanten gaan naar ${r.replyTo}.` : 'Antwoordadres verwijderd. Facturen e-mailen staat uit.' }; }
  catch (e) { fail(e); }
}
async function uploadLogo(ev: Event) {
  const input = ev.target as HTMLInputElement;
  const file = input.files?.[0];
  if (!file) return;
  const buf = new Uint8Array(await file.arrayBuffer());
  let bin = ''; for (const b of buf) bin += String.fromCharCode(b);
  try {
    await api('PUT', '/logo', { fileName: file.name, contentBase64: btoa(bin) });
    msg.value = { kind: 'ok', text: 'Logo opgeslagen. Het staat op elke factuur die je vanaf nu uitreikt.' };
    logoVersion.value++; await loadLogo();
  } catch (e) { fail(e); }
  input.value = '';
}
async function removeLogo() {
  try { await api('DELETE', '/logo'); msg.value = { kind: 'ok', text: 'Logo verwijderd. Al uitgereikte facturen houden hun logo.' }; await loadLogo(); }
  catch (e) { fail(e); }
}
const mfaReset = ref<{ id: string; name: string } | null>(null);
const mfaReason = ref('');
async function resetMfa() {
  if (!mfaReset.value) return;
  try {
    await api('POST', `/members/${mfaReset.value.id}/mfa-reset`, { reason: mfaReason.value });
    msg.value = { kind: 'ok', text: `Inloggen in twee stappen van ${mfaReset.value.name} is gereset. Bij de volgende keer inloggen stelt diegene een nieuwe authenticator-app in.` };
    mfaReset.value = null; mfaReason.value = '';
    members.value = await api('GET', '/members');
  } catch (e) { fail(e); }
}
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  [periods.value, audit.value, members.value, years.value, costCentres.value] = await Promise.all([api('GET', '/periods'), api('GET', '/audit-events?limit=100'), api('GET', '/members'), api('GET', '/fiscal-years'), api('GET', '/cost-centres')]);
  if (year.value === null || !years.value.some((y) => y.year === year.value)) year.value = years.value.find((y) => !y.closed_at)?.year ?? years.value.at(-1)?.year ?? null;
  await loadPreview();
  [retention.value, accounts.value] = await Promise.all([api('GET', '/retention'), api('GET', '/accounts')]);
  await loadInvitations();
  await loadLogo();
}
async function loadPreview() { preview.value = year.value === null ? null : await api('GET', `/fiscal-years/${year.value}/close`); }
async function addYear() {
  try { await api('POST', '/fiscal-years', { year: Number(newYear.value) }); msg.value = { kind: 'ok', text: `Boekjaar ${newYear.value} is aangemaakt.` }; year.value = Number(newYear.value); newYear.value = ''; await load(); }
  catch (e) { fail(e); }
}
async function closeYear() {
  try {
    const r = await api('POST', `/fiscal-years/${year.value}/close`, {}, { idempotent: true });
    msg.value = { kind: 'ok', text: `Boekjaar ${r.year} is afgesloten. Resultaat ${euro(r.result)} staat op 0900.${r.nextYearCreated ? ` Boekjaar ${r.year + 1} is aangemaakt.` : ''}` };
    await load();
  } catch (e) { fail(e); }
}
async function resultToEquity() {
  try {
    const r = await api('POST', `/fiscal-years/${year.value}/result-to-equity`, {}, { idempotent: true });
    msg.value = { kind: 'ok', text: `Resultaat en privé van ${r.year} staan op 0500 Eigen vermogen (${euro(r.toEquity)}), geboekt op ${datum(r.date)}.` };
    await load();
  } catch (e) { fail(e); }
}
async function reopenYear() {
  try {
    await api('POST', `/fiscal-years/${year.value}/reopen`, { reason: reopenReason.value });
    msg.value = { kind: 'ok', text: `Boekjaar ${year.value} is heropend. De afsluitboeking is tegengeboekt.` }; reopenReason.value = ''; await load();
  } catch (e) { fail(e); }
}
onMounted(load);
async function setHold(hold: boolean) {
  try {
    await api('POST', '/retention/hold', { hold, reason: hold ? holdReason.value : null });
    msg.value = { kind: 'ok', text: hold ? 'Bewaarstop staat aan: er wordt niets verwijderd tot je hem opheft.' : 'Bewaarstop is opgeheven.' }; holdReason.value = ''; await load();
  } catch (e) { fail(e); }
}
async function setYears(a: any, realEstate: boolean) {
  try {
    await api('POST', `/accounts/${a.code}/retention`, { years: realEstate ? 10 : 7 });
    msg.value = { kind: 'ok', text: `${a.code} ${a.name}: bewaartermijn ${realEstate ? 10 : 7} jaar.` }; await load();
  } catch (e) { fail(e); }
}
const caseLine = (c: any) => `${c.total} in totaal: ${c.open} nog open, ${c.yearNotClosed} in een boekjaar dat nog niet is afgesloten, ${c.running} binnen de bewaartermijn, ${c.due} te verwijderen`;
async function setStatus(p: any, status: string) {
  try { await api('POST', `/periods/${p.id}/status`, { status, reason: reason.value }); msg.value = { kind: 'ok', text: `Periode ${datum(p.start_date)} is nu ${statusNl[status]}.` }; await load(); }
  catch (e) { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; }
}
const account = ref({ code: '', name: '', type: 'expense' });
const typeNl: Record<string, string> = { expense: 'kosten', revenue: 'omzet of overige opbrengst', asset: 'bezitting', liability: 'schuld', equity: 'eigen vermogen' };
const typeLabel = (a: any) => (a.type === 'revenue' ? (a.code.startsWith('8') ? 'omzet' : 'overige opbrengst') : typeNl[a.type]);
async function setRgs(a: any, event: Event) {
  const rgsCode = (event.target as HTMLInputElement).value.trim();
  try { await api('POST', `/accounts/${a.code}/rgs`, { rgsCode }); msg.value = { kind: 'ok', text: rgsCode ? `RGS-code van ${a.code} opgeslagen.` : `RGS-code van ${a.code} verwijderd.` }; await load(); } catch (e) { fail(e); }
}
async function addAccount() {
  try { await api('POST', '/accounts', account.value); msg.value = { kind: 'ok', text: `Rekening ${account.value.code} toegevoegd.` }; account.value = { code: '', name: '', type: 'expense' }; await load(); }
  catch (e) { fail(e); }
}
async function patchAccount(a: any, change: Record<string, unknown>) {
  try { await api('PATCH', `/accounts/${a.id}`, change); await load(); } catch (e) { fail(e); }
}
async function addCostCentre() {
  try { await api('POST', '/cost-centres', cc.value); msg.value = { kind: 'ok', text: `Kostenplaats ${cc.value.code.toUpperCase()} toegevoegd.` }; cc.value = { code: '', name: '' }; await load(); }
  catch (e) { fail(e); }
}
async function patchCostCentre(k: any, change: Record<string, unknown>) {
  try { await api('PATCH', `/cost-centres/${k.id}`, change); await load(); } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Periodes, kostenplaatsen en logboek</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card table-wrap">
    <h2>Boekperiodes</h2>
    <div class="field"><label for="reason">Reden bij heropenen</label><input id="reason" v-model="reason" /></div>
    <table><thead><tr><th>Periode</th><th>Status</th><th></th></tr></thead>
      <tbody><tr v-for="p in periods" :key="p.id"><td>{{ datum(p.start_date) }} t/m {{ datum(p.end_date) }}</td><td>{{ statusNl[p.status] }}</td>
        <td><button v-if="p.status !== 'locked'" class="secondary" @click="setStatus(p, 'locked')">Afsluiten</button>
          <button v-if="p.status !== 'open' && session.role === 'owner'" class="secondary" @click="setStatus(p, 'open')">Heropenen</button></td></tr></tbody></table>
  </div>
  <div class="card" data-testid="year-end">
    <h2>Jaarafsluiting</h2>
    <p class="hint">Bij het afsluiten gaan alle opbrengst- en kostenrekeningen van het jaar naar 0900 Resultaat lopend boekjaar, gedateerd op de laatste dag.
      Daarna zijn alle periodes van dat jaar afgesloten. De balansrekeningen lopen gewoon door naar het volgende jaar.</p>
    <div class="row">
      <div class="field"><label for="ye-year">Boekjaar</label>
        <select id="ye-year" v-model="year" @change="loadPreview"><option v-for="y in years" :key="y.year" :value="y.year">{{ y.year }}{{ y.closed_at ? ' (afgesloten)' : '' }}</option></select></div>
      <div class="field"><label for="ye-new">Nieuw boekjaar</label><input id="ye-new" v-model="newYear" inputmode="numeric" placeholder="bijv. 2027" /></div>
      <button type="button" class="secondary shrink" @click="addYear">Boekjaar toevoegen</button>
    </div>
    <template v-if="preview">
      <p><span :class="['badge', preview.closed ? 'ok' : 'warn']" data-testid="year-status">{{ preview.closed ? 'afgesloten' : 'open' }}</span>
        Resultaat {{ preview.from && datum(preview.from) }} t/m {{ datum(preview.to) }}: <strong data-testid="year-result">{{ euro(preview.result) }}</strong></p>
      <div v-for="b in preview.blockers.filter((x: any) => x.code !== 'ALREADY_CLOSED')" :key="b.code" class="alert error" :data-testid="`year-blocker-${b.code}`">{{ b.message }}</div>
      <div v-for="w in preview.warnings" :key="w.code" class="alert warn" :data-testid="`year-warning-${w.code}`">{{ w.message }}</div>
      <table v-if="preview.lines.length"><caption class="sr-only">Afsluitboeking</caption>
        <thead><tr><th>Rekening</th><th>Kostenplaats</th><th class="num">Debet</th><th class="num">Credit</th></tr></thead>
        <tbody><tr v-for="l in preview.lines" :key="`${l.code}-${l.costCentre ?? ''}`"><td>{{ l.code }}</td><td>{{ l.costCentre }}</td><td class="num">{{ Number(l.debit) ? euro(l.debit) : '' }}</td><td class="num">{{ Number(l.credit) ? euro(l.credit) : '' }}</td></tr></tbody></table>
      <p v-else-if="!preview.closed" class="muted">Geen opbrengsten of kosten in dit jaar: er komt geen afsluitboeking, alleen de periodes worden afgesloten.</p>
      <p v-if="preview.equity?.moved" class="muted">Het resultaat en de privéopnamen staan op 0500 Eigen vermogen.</p>
      <div v-else-if="preview.equity?.possible" class="alert info" data-testid="year-equity">
        <p>Heb je een eenmanszaak? Boek het resultaat dan over naar je eigen vermogen: {{ euro(preview.equity.result) }} van 0900 en {{ euro(preview.equity.privateBalance) }} van 0510 Privé. Samen {{ euro(preview.equity.toEquity) }} naar 0500, op 1 januari {{ Number(year) + 1 }}. Bij een bv beslissen de aandeelhouders over de winst; gebruik deze knop dan niet.</p>
        <button v-if="session.role !== 'viewer'" type="button" class="secondary" @click="resultToEquity">Naar eigen vermogen boeken</button>
      </div>
      <div class="row" style="margin-top: 12px">
        <button v-if="!preview.closed" class="shrink" :disabled="!preview.canClose" @click="closeYear">Boekjaar {{ year }} afsluiten</button>
        <template v-if="preview.closed && session.role === 'owner'">
          <div class="field"><label for="ye-reason">Reden voor heropenen</label><input id="ye-reason" v-model="reopenReason" /></div>
          <button class="danger shrink" @click="reopenYear">Boekjaar heropenen</button>
        </template>
      </div>
    </template>
  </div>
  <div v-if="retention" class="card" data-testid="retention">
    <h2>Bewaartermijn</h2>
    <p class="hint">De administratie wordt {{ retention.defaultYears }} jaar bewaard, gegevens over onroerende zaken {{ retention.realEstateYears }} jaar.
      De termijn telt vanaf het einde van het boekjaar waarin een factuur of rekening helemaal is afgehandeld. Daarna verwijdert het systeem automatisch
      de persoonsgegevens en de inhoud (namen, adressen, IBAN, omschrijvingen, PDF's en bankbestanden). De bedragen blijven staan, zodat alle saldi en rapporten gelijk blijven.
      Klanten en leveranciers zonder factuur of rekening worden verwijderd als hun gegevens {{ retention.defaultYears }} jaar niet zijn gewijzigd. Vraagt iemand om eerder verwijderd te worden, gebruik dan de knop op de pagina Relaties.</p>
    <p><span :class="['badge', retention.hold ? 'warn' : 'ok']" data-testid="retention-hold">{{ retention.hold ? 'bewaarstop actief' : 'automatisch verwijderen actief' }}</span>
      <template v-if="retention.hold"> Reden: {{ retention.holdReason }}</template></p>
    <ul>
      <li>Verkoopfacturen: {{ caseLine(retention.invoices) }}</li>
      <li>Inkoopfacturen: {{ caseLine(retention.bills) }}</li>
      <li data-testid="retention-next">Eerstvolgende verwijderdatum: {{ retention.nextEraseFrom ? datum(retention.nextEraseFrom) : 'nog geen' }}</li>
      <li>Al verwijderd: {{ retention.erased.invoices }} verkoopfacturen, {{ retention.erased.bills }} inkoopfacturen, {{ retention.erased.bankItems }} bankregels, {{ retention.erased.parties }} relaties</li>
    </ul>
    <template v-if="session.role === 'owner'">
      <div class="row" v-if="!retention.hold">
        <div class="field"><label for="hold-reason">Reden voor bewaarstop (bijv. boekenonderzoek, bezwaar of beroep)</label><input id="hold-reason" v-model="holdReason" /></div>
        <button class="secondary shrink" @click="setHold(true)">Bewaarstop instellen</button>
      </div>
      <button v-else class="secondary" @click="setHold(false)">Bewaarstop opheffen</button>
      <details style="margin-top: 12px">
        <summary>Rekeningen met gegevens over onroerende zaken (10 jaar)</summary>
        <p class="hint">Alle rekeningen staan standaard op 7 jaar, ook huur (4100). Vink een rekening aan als de boekingen erop over onroerende zaken gaan, bijvoorbeeld de aankoop of verbouwing van een pand. Twijfel je, vraag het je boekhouder. Persoonsgegevens langer bewaren dan nodig mag niet: leg in je privacyverklaring uit waarom je 10 jaar kiest.</p>
        <table><caption class="sr-only">Bewaartermijn per rekening</caption><tbody>
          <tr v-for="a in accounts" :key="a.id"><td><label :for="`re-${a.code}`">{{ a.code }} {{ a.name }}</label></td>
            <td><input :id="`re-${a.code}`" type="checkbox" :checked="a.retention_years === 10" @change="setYears(a, ($event.target as HTMLInputElement).checked)" /></td></tr>
        </tbody></table>
      </details>
    </template>
  </div>
  <div class="card table-wrap" data-testid="grootboekrekeningen">
    <h2>Grootboekrekeningen</h2>
    <p class="hint">Voeg een rekening toe als de standaardrekeningen niet genoeg zijn, bijvoorbeeld voor een lening, ontvangen rente of een eigen omzetgroep. Een omzetrekening (8000 tot en met 8999) kies je op een factuur- of offerteregel. Nummer en soort liggen daarna vast.
      Een rekening die je niet meer nodig hebt zet je uit; wat erop geboekt is, blijft staan. Vaste rekeningen gebruikt het systeem zelf.</p>
    <p class="hint">Een RGS-code (Referentie Grootboekschema) is niet verplicht. Vul hem alleen in als je boekhouder erom vraagt; hij gaat dan mee in de export.</p>
    <table><thead><tr><th>Rekening</th><th>Soort</th><th>RGS-code</th><th>Status</th><th></th></tr></thead>
      <tbody><tr v-for="a in accounts" :key="a.id"><td>{{ a.code }} {{ a.name }}</td><td>{{ typeLabel(a) }}</td>
        <td><input v-if="session.role !== 'viewer'" :value="a.rgs_code ?? ''" :aria-label="`RGS-code ${a.code}`" maxlength="21" @change="setRgs(a, $event)" /><template v-else>{{ a.rgs_code }}</template></td><td>{{ a.system_role ? 'vast' : a.is_active ? 'actief' : 'uit' }}</td>
        <td><button v-if="!a.system_role && session.role !== 'viewer'" class="secondary" @click="patchAccount(a, { isActive: !a.is_active })">{{ a.is_active ? 'Uitzetten' : 'Aanzetten' }}</button></td></tr></tbody></table>
    <form v-if="session.role !== 'viewer'" class="row" @submit.prevent="addAccount">
      <div class="field"><label for="acc-code">Rekeningnummer</label><input id="acc-code" v-model="account.code" inputmode="numeric" maxlength="4" required /></div>
      <div class="field"><label for="acc-name">Naam rekening</label><input id="acc-name" v-model="account.name" maxlength="100" required /></div>
      <div class="field"><label for="acc-type">Soort rekening</label><select id="acc-type" v-model="account.type"><option v-for="(label, t) in typeNl" :key="t" :value="t">{{ label }}</option></select></div>
      <button type="submit" class="shrink">Rekening toevoegen</button>
    </form>
  </div>
  <div class="card table-wrap">
    <h2>Kostenplaatsen</h2>
    <p class="hint">Elke omzet- en kostenregel hoort bij een kostenplaats (bijvoorbeeld een project). Kies je niets, dan geldt de standaard. Btw en balans veranderen er niet door.</p>
    <table><thead><tr><th>Code</th><th>Naam</th><th>Status</th><th></th></tr></thead>
      <tbody><tr v-for="k in costCentres" :key="k.id"><td>{{ k.code }}</td><td>{{ k.name }}</td><td>{{ k.is_default ? 'standaard' : k.is_active ? 'actief' : 'uit' }}</td>
        <td><button v-if="k.is_active && !k.is_default" class="secondary" @click="patchCostCentre(k, { makeDefault: true })">Maak standaard</button>
          <button v-if="k.is_active && !k.is_default" class="secondary" @click="patchCostCentre(k, { isActive: false })">Uitzetten</button>
          <button v-if="!k.is_active" class="secondary" @click="patchCostCentre(k, { isActive: true })">Aanzetten</button></td></tr></tbody></table>
    <form class="row" @submit.prevent="addCostCentre">
      <div class="field"><label for="cccode">Code</label><input id="cccode" v-model="cc.code" maxlength="12" required /></div>
      <div class="field"><label for="ccname">Naam</label><input id="ccname" v-model="cc.name" maxlength="100" required /></div>
      <button type="submit" class="shrink">Kostenplaats toevoegen</button>
    </form>
  </div>
  <CashBasis />
  <SmallBusinessScheme />
  <div class="card" data-testid="logo"><h2>Logo op facturen</h2>
    <p class="hint">PNG of JPEG, maximaal 1 MB. Het logo komt rechtsboven op elke factuur en creditnota die je vanaf nu uitreikt
      (maximaal 150 × 60 punt, verhouding blijft gelijk). Een al uitgereikte factuur verandert niet.</p>
    <p v-if="hasLogo"><img :src="`/api/v1/workspaces/${session.workspaceId}/logo?v=${logoVersion}`" alt="Huidig logo" class="logo-preview" /></p>
    <p v-else class="muted">Nog geen logo.</p>
    <div v-if="session.role === 'owner'" class="row">
      <div class="field"><label for="logo-file">{{ hasLogo ? 'Ander logo kiezen' : 'Logo kiezen' }}</label><input id="logo-file" type="file" accept="image/png,image/jpeg" @change="uploadLogo" /></div>
      <div v-if="hasLogo" class="field"><button type="button" class="secondary shrink" @click="removeLogo">Logo verwijderen</button></div>
    </div>
  </div>
  <div class="card" data-testid="antwoordadres"><h2>Facturen e-mailen</h2>
    <p class="hint">Je klant krijgt de factuur van een adres waarop niemand meeleest. Antwoorden gaan daarom naar het adres hieronder; je klant kan dit adres zien. Zolang het leeg is, kun je geen facturen e-mailen.</p>
    <form v-if="session.role === 'owner' && replyTo !== null" class="row" @submit.prevent="saveReplyTo">
      <div class="field"><label for="reply-to">Antwoordadres voor klanten</label><input id="reply-to" v-model="replyTo" type="email" maxlength="200" /></div>
      <button type="submit" class="shrink">Antwoordadres opslaan</button>
    </form>
    <p v-else-if="session.role !== 'owner'">{{ replyTo || 'Nog niet ingesteld.' }}</p>
  </div>
  <div class="card table-wrap"><h2>Toegang</h2>
    <table><tbody><tr v-for="m in members" :key="m.id"><td>{{ m.display_name }}</td><td>{{ m.email }}</td><td>{{ roleNl[m.role] ?? m.role }}</td>
      <td><span :class="['badge', m.mfa_enabled ? 'ok' : 'warn']">twee stappen {{ m.mfa_enabled ? 'aan' : 'uit' }}</span></td>
      <td><button v-if="session.role === 'owner' && m.role !== 'owner' && m.mfa_enabled" class="secondary" @click="mfaReset = { id: m.id, name: m.display_name }; mfaReason = ''">Twee stappen resetten</button></td></tr></tbody></table>
    <form v-if="mfaReset" class="card" data-testid="mfa-reset" @submit.prevent="resetMfa">
      <h3>Inloggen in twee stappen resetten voor {{ mfaReset.name }}</h3>
      <p class="hint">Alleen doen als je zeker weet dat je met deze persoon zelf spreekt (bijvoorbeeld telefonisch), en die telefoon en herstelcodes kwijt is.
        Diegene wordt overal uitgelogd, houdt het wachtwoord en stelt daarna een nieuwe authenticator-app in. De reden komt in het logboek.</p>
      <div class="field"><label for="mfa-reason">Reden</label><input id="mfa-reason" v-model="mfaReason" required minlength="5" maxlength="500" /></div>
      <div class="row"><button type="submit" class="danger shrink">Resetten</button><button type="button" class="secondary shrink" @click="mfaReset = null">Annuleren</button></div>
    </form>
    <template v-if="session.role === 'owner'">
      <h3>Iemand uitnodigen</h3>
      <form class="row" @submit.prevent="invite">
        <div class="field"><label for="inv-email">E-mailadres</label><input id="inv-email" v-model="inv.email" type="email" required /></div>
        <div class="field"><label for="inv-role">Rol</label><select id="inv-role" v-model="inv.role"><option value="bookkeeper">Boekhouder</option><option value="viewer">Meekijker</option></select></div>
        <div class="field"><button type="submit" class="shrink">Uitnodigen</button></div>
      </form>
      <div v-if="inviteLink" class="field"><label for="inv-link">Uitnodigingslink (eenmalig, 7 dagen geldig)</label><input id="inv-link" :value="inviteLink" readonly @focus="($event.target as HTMLInputElement).select()" /></div>
      <table v-if="invitations.length"><caption>Openstaande uitnodigingen</caption>
        <tbody><tr v-for="i in invitations" :key="i.id"><td>{{ i.email }}</td><td>{{ roleNl[i.role] }}</td><td>geldig tot {{ datum(i.expires_at) }}</td>
          <td><button class="secondary" @click="withdraw(i.id)">Intrekken</button></td></tr></tbody></table>
    </template></div>
  <div class="card table-wrap"><h2>Logboek (laatste 100)</h2>
    <table><thead><tr><th>Tijd</th><th>Wie</th><th>Actie</th><th>Details</th></tr></thead>
      <tbody><tr v-for="a in audit" :key="a.id"><td>{{ new Date(a.created_at).toLocaleString('nl-NL', { timeZone: 'Europe/Amsterdam' }) }}</td><td>{{ a.actor }}</td><td>{{ a.action }}</td><td><code>{{ JSON.stringify(a.data) }}</code></td></tr></tbody></table></div>
</template>
