<script lang="ts">
let nextMsg: { kind: string; text: string } | null = null;
</script>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue';
import { api, ApiError, datum, euro, session, toDecimal, today } from '../api';
import { mailStatus, pending } from '../mail';
import ListFilter from '../components/ListFilter.vue';
import ProductPicker from '../components/ProductPicker.vue';
import TurnoverAccount from '../components/TurnoverAccount.vue';
import { loadTreatments, standardVat, vatLabel } from '../vat';
import ReverseChargeHint from '../components/ReverseChargeHint.vue';
import RecurringForm from '../components/RecurringForm.vue';
import RecurringList from '../components/RecurringList.vue';
import { useListFilter } from '../listFilter';

const props = defineProps<{ route: string }>();
const list = ref<any[]>([]);
const filter = useListFilter('invoices', list, { text: ['number', 'customer_name'], date: 'invoice_date', amount: 'gross_total' });
const customers = ref<any[]>([]);
const treatments = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const products = ref<any[]>([]);
const accounts = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const detail = ref<any>(null);
const showNew = ref(false);
const newCustomer = reactive({ name: '', addressLine: '', postalCode: '', city: '', vatNumber: '' });
const draft = reactive({ customerId: '', invoiceDate: today(), supplyDate: today(), lines: [{ description: '', quantity: '1', unitPrice: '', vatCode: 'NL_HIGH_21', costCentre: '', revenueAccount: '' }] });

const statusClass = (s: string) => ({ betaald: 'ok', vervallen: 'bad', 'deels betaald': 'warn', openstaand: 'warn', 'te restitueren': 'bad' } as any)[s] ?? '';
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message + (e.detail?.problems ? ' ' + e.detail.problems.join(' ') : '') : 'Er ging iets mis.' }; };

async function load() {
  [list.value, customers.value, costCentres.value, products.value, accounts.value] = await Promise.all([api('GET', '/sales-invoices'), api('GET', '/customers'), api('GET', '/cost-centres'), api('GET', '/products'), api('GET', '/accounts')]);
  treatments.value = await loadTreatments('forSales');
  for (const l of draft.lines) if (l.vatCode === 'NL_HIGH_21') l.vatCode = standardVat.value;
  const id = props.route.split('/')[1];
  detail.value = id ? await api('GET', `/sales-invoices/${id}`) : null;
}
onMounted(() => {
  if (nextMsg) { msg.value = nextMsg; nextMsg = null; }
  load();
});
const canMail = computed(() => detail.value?.status === 'issued' && !detail.value.erased_at && detail.value.kind !== 'opening_item' && session.role !== 'viewer');
const canCopy = computed(() => detail.value?.kind === 'invoice' && !detail.value.erased_at && session.role !== 'viewer');
const canEditDraft = computed(() => detail.value?.status === 'draft' && detail.value?.kind === 'invoice' && session.role !== 'viewer');
const copying = ref(false);
const editing = ref(false);
const confirmDelete = ref(false);
const repeating = ref(false);
const canRepeat = computed(() => detail.value?.status === 'issued' && detail.value.kind === 'invoice' && !detail.value.erased_at && session.role !== 'viewer');
function repeated(text: string) { repeating.value = false; msg.value = { kind: 'ok', text }; }
const editDraft = reactive({ customerId: '', invoiceDate: '', supplyDate: '', dueDate: '', lines: [] as { description: string; quantity: string; unitPrice: string; vatCode: string; costCentre: string; revenueAccount: string }[] });

const trimQty = (v: string) => v.replace(/(\.\d*?[1-9])0+$|\.0+$/, '$1');
const trimPrice = (v: string) => v.replace(/(\.\d{2}\d*?)0+$/, '$1');

async function copyInvoice() {
  if (copying.value) return;
  copying.value = true;
  msg.value = null;
  try {
    const sourceLabel = detail.value.number ? `factuur ${detail.value.number}` : 'het eerdere concept';
    const r = await api('POST', `/sales-invoices/${detail.value.id}/copy`, {}, { idempotent: true });
    nextMsg = { kind: 'ok', text: `Concept gemaakt op basis van ${sourceLabel}. Controleer de gegevens en reik de factuur uit.` };
    location.hash = `facturen/${r.id}`;
  } catch (e) { fail(e); } finally { copying.value = false; }
}

function startEdit() {
  msg.value = null;
  editDraft.customerId = detail.value.customer_id;
  editDraft.invoiceDate = detail.value.invoice_date.slice(0, 10);
  editDraft.supplyDate = detail.value.supply_date.slice(0, 10);
  editDraft.dueDate = detail.value.due_date.slice(0, 10);
  editDraft.lines = detail.value.lines.map((l: any) => ({
    description: l.description,
    quantity: trimQty(String(l.quantity)),
    unitPrice: trimPrice(String(l.unit_price)),
    vatCode: l.vat_code,
    costCentre: l.cost_centre ?? '',
    revenueAccount: l.revenue_account === '8000' ? '' : l.revenue_account ?? '',
  }));
  editing.value = true;
}

async function deleteDraft() {
  msg.value = null;
  try {
    await api('DELETE', `/sales-invoices/${detail.value.id}`, undefined, { headers: { 'if-match': `"${detail.value.version}"` } });
    nextMsg = { kind: 'ok', text: 'Concept is verwijderd.' };
    location.hash = 'facturen';
  } catch (e) { confirmDelete.value = false; fail(e); }
}

async function saveEdit() {
  msg.value = null;
  try {
    await api('PUT', `/sales-invoices/${detail.value.id}`, {
      customerId: editDraft.customerId,
      invoiceDate: editDraft.invoiceDate,
      supplyDate: editDraft.supplyDate,
      dueDate: editDraft.dueDate || undefined,
      lines: editDraft.lines.map((l) => ({ ...l, quantity: toDecimal(l.quantity), unitPrice: toDecimal(l.unitPrice), costCentre: l.costCentre || undefined, revenueAccount: l.revenueAccount || undefined })),
    }, { headers: { 'if-match': `"${detail.value.version}"` } });
    editing.value = false;
    msg.value = { kind: 'ok', text: 'Concept is opgeslagen.' };
    await load();
  } catch (e) { fail(e); }
}

const preview = computed(() => {
  // Display estimate only; the server calculates the authoritative amounts.
  let net = 0, vat = 0;
  for (const l of draft.lines) {
    const t = treatments.value.find((x) => x.code === l.vatCode);
    const n = Math.round(Number(toDecimal(l.quantity || '0')) * Number(toDecimal(l.unitPrice || '0')) * 100) / 100;
    net += n; vat += t ? (n * t.rateBp) / 10000 : 0;
  }
  return { net: net.toFixed(2), vat: (Math.round(vat * 100) / 100).toFixed(2) };
});

async function addCustomer() {
  try {
    const c = await api('POST', '/customers', newCustomer);
    await load(); draft.customerId = c.id; Object.assign(newCustomer, { name: '', addressLine: '', postalCode: '', city: '', vatNumber: '' });
  } catch (e) { fail(e); }
}
async function saveDraft() {
  msg.value = null;
  try {
    const r = await api('POST', '/sales-invoices', { ...draft, lines: draft.lines.map((l) => ({ ...l, quantity: toDecimal(l.quantity), unitPrice: toDecimal(l.unitPrice), costCentre: l.costCentre || undefined, revenueAccount: l.revenueAccount || undefined })) });
    showNew.value = false; location.hash = `facturen/${r.id}`;
  } catch (e) { fail(e); }
}
async function issue() {
  try {
    const r = await api('POST', `/sales-invoices/${detail.value.id}/issue`, {}, { idempotent: true });
    await load(); // first the new state, then the message: a quick next click must not act on the old draft
    const late = (r.warnings ?? []).map((w: any) => w.message).join(' ');
    msg.value = late ? { kind: 'warn', text: `Factuur ${r.number} is uitgereikt en geboekt. ${late}` } : { kind: 'ok', text: `Factuur ${r.number} is uitgereikt en geboekt.` };
  } catch (e) { fail(e); }
}
// Sending happens in the background: look again until the message is sent or failed.
const mailConfirm = ref<'' | 'invoice' | 'reminder'>('');
const canRemind = computed(() => canMail.value && detail.value.kind === 'invoice' && Number(detail.value.outstanding) > 0 && detail.value.due_date < today());
const sending = ref(false);
let poll: ReturnType<typeof setTimeout> | undefined;
onUnmounted(() => clearTimeout(poll));
async function refreshMails(id: string, tries: number) {
  try {
    const d = await api('GET', `/sales-invoices/${id}`);
    if (detail.value?.id !== id) return;
    detail.value.emails = d.emails;
    if (tries > 0 && d.emails.some(pending)) poll = setTimeout(() => refreshMails(id, tries - 1), 2000);
  } catch { /* the list is refreshed the next time the page opens */ }
}
async function sendMail() {
  if (sending.value) return;
  sending.value = true;
  try {
    const { id, customer_email: to, outstanding } = detail.value;
    if (mailConfirm.value === 'reminder') await api('POST', `/sales-invoices/${id}/reminder`, { to, amountDue: outstanding }, { idempotent: true });
    else await api('POST', `/sales-invoices/${id}/email`, { to }, { idempotent: true });
    msg.value = { kind: 'ok', text: `De e-mail aan ${to} staat klaar en wordt nu verstuurd.` };
    mailConfirm.value = ''; clearTimeout(poll); await refreshMails(id, 45);
  } catch (e) { fail(e); } finally { sending.value = false; }
}
const reverseReason = ref('');
async function reverse(a: any) {
  const reason = reverseReason.value.trim();
  if (reason.length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  try { await api('POST', `/bank-allocations/${a.id}/reverse`, { reason }, { idempotent: true }); msg.value = { kind: 'ok', text: 'Toewijzing teruggedraaid.' }; await load(); } catch (e) { fail(e); }
}
const creditQty = ref<Record<number, string>>({});
const refundConfirmed = ref(false);
async function reverseRefund(r: any) {
  const reason = reverseReason.value.trim();
  if (reason.length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  try { await api('POST', `/refunds/${r.id}/reverse`, { reason }, { idempotent: true }); msg.value = { kind: 'ok', text: 'Terugbetaling teruggedraaid.' }; await load(); } catch (e) { fail(e); }
}
const creditable = computed(() => (detail.value?.creditable_lines ?? []).filter((l: any) => Number(l.remaining) > 0));
async function credit(all: boolean) {
  const reason = reverseReason.value.trim();
  if (reason.length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  const lines = all ? undefined : Object.entries(creditQty.value).filter(([, q]) => q && q.trim() !== '' && Number(toDecimal(q)) > 0)
    .map(([lineNo, q]) => ({ lineNo: Number(lineNo), quantity: toDecimal(q) }));
  if (!all && !lines!.length) { msg.value = { kind: 'error', text: 'Vul bij minstens één regel een aantal in.' }; return; }
  try {
    const r = await api('POST', `/sales-invoices/${detail.value.id}/credit`, { date: today(), reason, lines, refund: refundConfirmed.value }, { idempotent: true });
    msg.value = { kind: 'ok', text: `Creditnota ${r.number} gemaakt.` }; creditQty.value = {}; reverseReason.value = ''; refundConfirmed.value = false; await load();
  } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Facturen</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>

  <div v-if="detail" class="card" data-testid="invoice-detail">
    <p><a href="#facturen">← Alle facturen</a></p>
    <h2>{{ detail.kind === 'credit_note' ? 'Creditnota' : 'Factuur' }} {{ detail.number ?? '(concept)' }} – {{ detail.customer_name }}</h2>
    <div v-if="detail.erased_at" class="alert warn" data-testid="invoice-erased">De bewaartermijn van deze factuur is verstreken. De inhoud, de klantgegevens en de PDF zijn verwijderd; de bedragen staan nog in de boekhouding.</div>
    <p><span :class="['badge', statusClass(detail.display_status)]" data-testid="invoice-status">{{ detail.display_status }}</span>
      Factuurdatum {{ datum(detail.invoice_date) }} · leverdatum {{ datum(detail.supply_date) }} · vervaldatum {{ datum(detail.due_date) }}</p>
    <p v-if="detail.quote" data-testid="from-quote">Gemaakt van offerte <a :href="`#offertes/${detail.quote.id}`">{{ detail.quote.number }}</a>.</p>
    <div v-if="detail.deadline && detail.deadline.state !== 'ok' && detail.deadline.state !== 'on_time'"
      :class="['alert', detail.deadline.state === 'soon' ? 'warn' : 'error']" data-testid="deadline-warning">
      <template v-if="detail.status === 'draft' && detail.deadline.state === 'soon'">
        Verstuur deze factuur uiterlijk {{ datum(detail.deadline.deadline) }} ({{ detail.deadline.daysLeft === 0 ? 'vandaag' : `nog ${detail.deadline.daysLeft} dag(en)` }}). De wet vraagt een factuur uiterlijk op de 15e van de maand na levering.</template>
      <template v-else-if="detail.status === 'draft'">
        De termijn is verstreken: deze factuur had uiterlijk {{ datum(detail.deadline.deadline) }} verstuurd moeten zijn ({{ detail.deadline.daysLate }} dag(en) te laat). Reik hem zo snel mogelijk uit.</template>
      <template v-else>
        Deze factuur is {{ detail.deadline.daysLate }} dag(en) na de termijn van {{ datum(detail.deadline.deadline) }} uitgereikt.</template>
    </div>
    <div class="table-wrap"><table>
      <thead><tr><th>Omschrijving</th><th class="num">Aantal</th><th class="num">Prijs</th><th>Btw</th><th>Kostenplaats</th><th class="num">Bedrag</th></tr></thead>
      <tbody><tr v-for="l in detail.lines" :key="l.line_no"><td>{{ l.description }}</td><td class="num">{{ Number(l.quantity) }}</td><td class="num">{{ euro(l.unit_price) }}</td><td>{{ vatLabel(l.vat_code) }}</td><td>{{ l.cost_centre }}</td><td class="num">{{ euro(l.net) }}</td></tr></tbody>
      <tfoot>
        <tr><td colspan="5">Subtotaal</td><td class="num">{{ euro(detail.net_total) }}</td></tr>
        <tr><td colspan="5">Btw</td><td class="num">{{ euro(detail.vat_total) }}</td></tr>
        <tr><td colspan="5">Totaal</td><td class="num">{{ euro(detail.gross_total) }}</td></tr>
        <tr v-if="detail.status === 'issued'"><td colspan="5">Openstaand</td><td class="num" data-testid="invoice-outstanding">{{ euro(detail.outstanding) }}</td></tr>
      </tfoot>
    </table></div>
    <div v-if="detail.status === 'issued'" class="field" style="margin-top: 12px"><label for="reason">Reden (voor terugdraaien of creditnota)</label>
      <input id="reason" v-model="reverseReason" /><div class="hint">Wordt vastgelegd in het logboek.</div></div>
    <div class="row" style="margin-top: 12px">
      <button v-if="detail.status === 'draft'" class="shrink" @click="issue">Factuur uitreiken</button>
      <button v-if="canEditDraft && !editing" class="secondary shrink" @click="startEdit">Concept bewerken</button>
      <button v-if="canEditDraft && !editing && !confirmDelete" class="danger shrink" @click="confirmDelete = true">Concept verwijderen</button>
      <button v-if="canCopy" class="secondary shrink" :disabled="copying" @click="copyInvoice">Kopiëren naar concept</button>
      <button v-if="canRepeat && !repeating" class="secondary shrink" @click="repeating = true">Herhalen</button>
      <a v-if="detail.status === 'issued' && !detail.erased_at" class="btn secondary shrink" :href="`/api/v1/workspaces/${detail.workspace_id}/sales-invoices/${detail.id}/pdf`" target="_blank" rel="noopener">PDF bekijken</a>
      <button v-if="detail.status === 'issued' && detail.kind === 'invoice' && creditable.length" class="secondary shrink" @click="credit(true)">Alles crediteren</button>
      <button v-if="canMail && detail.customer_email && !mailConfirm" class="secondary shrink" :disabled="detail.emails.some(pending)" @click="mailConfirm = 'invoice'">E-mailen naar klant</button>
      <button v-if="canRemind && detail.customer_email && !mailConfirm" class="secondary shrink" :disabled="detail.emails.some(pending)" @click="mailConfirm = 'reminder'">Herinnering sturen</button>
    </div>
    <RecurringForm v-if="repeating && canRepeat" :invoice-id="detail.id" :invoice-date="detail.invoice_date" @done="repeated" @cancel="repeating = false" />
    <div v-if="confirmDelete && canEditDraft && !editing" class="card" data-testid="delete-draft-confirm">
      <p>Dit concept voor <strong>{{ detail.customer_name }}</strong> ({{ euro(detail.gross_total) }}) verwijderen? Dit kan niet ongedaan worden gemaakt. Er is nog niets geboekt en er gaat geen factuurnummer verloren.</p>
      <div class="row"><button class="danger shrink" @click="deleteDraft">Definitief verwijderen</button><button class="secondary shrink" @click="confirmDelete = false">Annuleren</button></div>
    </div>
    <form v-if="editing && canEditDraft" class="card" style="margin-top: 12px" data-testid="edit-draft-form" @submit.prevent="saveEdit">
      <h3>Concept bewerken</h3>
      <div class="field"><label for="edit-cust">Klant</label>
        <select id="edit-cust" v-model="editDraft.customerId" required><option v-for="c in customers.filter((x) => !x.erased_at)" :key="c.id" :value="c.id">{{ c.name }}</option></select></div>
      <div class="row">
        <div class="field"><label for="edit-idate">Factuurdatum</label><input id="edit-idate" v-model="editDraft.invoiceDate" type="date" required /></div>
        <div class="field"><label for="edit-sdate">Leverdatum</label><input id="edit-sdate" v-model="editDraft.supplyDate" type="date" required /></div>
        <div class="field"><label for="edit-ddate">Vervaldatum</label><input id="edit-ddate" v-model="editDraft.dueDate" type="date" required /></div>
      </div>
      <fieldset v-for="(l, i) in editDraft.lines" :key="i" class="card"><legend>Regel {{ i + 1 }}</legend>
        <ProductPicker :id="`edit-product${i}`" :products="products" :line="l" />
        <div class="field"><label :for="`edit-desc${i}`">Omschrijving</label><input :id="`edit-desc${i}`" v-model="l.description" required /></div>
        <div class="row">
          <div><label :for="`edit-qty${i}`">Aantal</label><input :id="`edit-qty${i}`" v-model="l.quantity" inputmode="decimal" required /></div>
          <div><label :for="`edit-price${i}`">Prijs per stuk (excl. btw)</label><input :id="`edit-price${i}`" v-model="l.unitPrice" inputmode="decimal" required /></div>
          <div><label :for="`edit-vat${i}`">Btw</label><select :id="`edit-vat${i}`" v-model="l.vatCode">
            <option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}{{ t.enabled ? '' : ' – nog niet beschikbaar' }}</option></select></div>
          <div><label :for="`edit-cc${i}`">Kostenplaats</label><select :id="`edit-cc${i}`" v-model="l.costCentre"><option value="">Standaard</option>
            <option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.code" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
          <TurnoverAccount :id="`edit-rev${i}`" :accounts="accounts" :line="l" />
          <button v-if="editDraft.lines.length > 1" type="button" class="secondary shrink" @click="editDraft.lines.splice(i, 1)">Verwijderen</button>
        </div>
      </fieldset>
      <div class="row">
        <ReverseChargeHint :lines="editDraft.lines" :treatments="treatments" />
        <button type="button" class="secondary shrink" @click="editDraft.lines.push({ description: '', quantity: '1', unitPrice: '', vatCode: standardVat, costCentre: '', revenueAccount: '' })">Regel toevoegen</button>
        <button type="submit" class="shrink">Wijzigingen opslaan</button>
        <button type="button" class="secondary shrink" @click="editing = false">Annuleren</button>
      </div>
    </form>
    <p v-if="canMail && !detail.customer_email" class="muted">Wil je deze factuur e-mailen? Vul eerst het e-mailadres van de klant in bij <a href="#relaties">Relaties</a>.</p>
    <div v-if="mailConfirm && canMail" class="card" data-testid="mail-confirm">
      <template v-if="mailConfirm === 'reminder'">
        <p>Herinnering voor factuur {{ detail.number }} versturen naar <strong>{{ detail.customer_email }}</strong>? Nog te betalen: <strong>{{ euro(detail.outstanding) }}</strong>.</p>
        <p class="hint">Lees eerst je laatste bankafschrift in, zodat je niemand herinnert die al betaald heeft. De factuur gaat als PDF mee; er worden geen kosten of rente gerekend.</p>
      </template>
      <p v-else>{{ detail.kind === 'credit_note' ? 'Creditnota' : 'Factuur' }} {{ detail.number }} als PDF versturen naar <strong>{{ detail.customer_email }}</strong>?
        <template v-if="detail.emails.some((m: any) => m.kind === 'invoice' && m.status === 'sent')"> Let op: deze is al eerder verstuurd.</template></p>
      <div class="row"><button class="shrink" :disabled="sending" @click="sendMail">Nu versturen</button><button class="secondary shrink" @click="mailConfirm = ''">Annuleren</button></div>
    </div>
    <template v-if="detail.emails.length">
      <h2>E-mails</h2>
      <ul data-testid="invoice-emails"><li v-for="m in detail.emails" :key="m.id">{{ m.kind === 'reminder' ? `Herinnering (${euro(m.amount_due)}) aan ` : '' }}{{ m.recipient || 'adres verwijderd' }}: {{ mailStatus(m) }}</li></ul>
    </template>
    <template v-if="detail.kind === 'invoice' && creditable.length && detail.status === 'issued'">
      <h2>Gedeeltelijk crediteren</h2>
      <p class="muted">Vul per regel het aantal in dat je wilt crediteren. Prijs, btw-tarief en afronding komen van de oorspronkelijke factuur.</p>
      <div class="table-wrap"><table>
        <thead><tr><th>Regel</th><th>Omschrijving</th><th class="num">Nog te crediteren</th><th class="num">Aantal crediteren</th></tr></thead>
        <tbody><tr v-for="l in creditable" :key="l.line_no"><td>{{ l.line_no }}</td><td>{{ l.description }}</td><td class="num">{{ Number(l.remaining) }}</td>
          <td class="num"><label class="sr-only" :for="`cq-${l.line_no}`">Aantal crediteren regel {{ l.line_no }}</label>
            <input :id="`cq-${l.line_no}`" v-model="creditQty[l.line_no]" inputmode="decimal" style="max-width: 8em" /></td></tr></tbody>
      </table></div>
      <div class="row"><button class="secondary shrink" @click="credit(false)">Creditnota voor deze aantallen</button></div>
    </template>
    <div v-if="detail.kind === 'invoice' && creditable.length && detail.status === 'issued' && detail.allocations.some((a: any) => !a.reversed_at)" class="field">
      <label class="check"><input v-model="refundConfirmed" type="checkbox" /> De klant heeft al betaald: ik betaal het verschil terug</label>
      <div class="hint">Nodig als de creditnota hoger is dan wat nog openstaat. De terugbetaling koppel je daarna aan de uitgaande banktransactie.</div>
    </div>
    <p v-if="Number(detail.outstanding) < 0" class="alert error" data-testid="to-refund">Je moet de klant nog {{ euro(detail.outstanding.replace('-', '')) }} terugbetalen. Koppel de uitgaande betaling via Bank.</p>
    <template v-if="detail.refunds?.length">
      <h2>Terugbetalingen</h2>
      <div class="table-wrap"><table>
        <thead><tr><th>Bankdatum</th><th>Omschrijving</th><th class="num">Bedrag</th><th>Status</th><th></th></tr></thead>
        <tbody><tr v-for="r in detail.refunds" :key="r.id"><td>{{ datum(r.booking_date) }}</td><td>{{ r.bank_description }}</td><td class="num">{{ euro(r.amount) }}</td>
          <td>{{ r.reversed_at ? `teruggedraaid: ${r.reversal_reason}` : 'terugbetaald' }}</td>
          <td><button v-if="!r.reversed_at" class="danger" @click="reverseRefund(r)">Terugbetaling terugdraaien</button></td></tr></tbody>
      </table></div>
    </template>
    <template v-if="detail.credit_notes?.length">
      <h2>Creditnota's</h2>
      <ul><li v-for="cn in detail.credit_notes" :key="cn.id"><a :href="`#facturen/${cn.id}`">{{ cn.number }}</a> · {{ datum(cn.invoice_date) }} · {{ euro(cn.gross_total) }}</li></ul>
    </template>
    <template v-if="detail.allocations.length">
      <h2>Betalingen</h2>
      <div class="table-wrap"><table>
        <thead><tr><th>Bankdatum</th><th>Omschrijving</th><th class="num">Bedrag</th><th>Status</th><th></th></tr></thead>
        <tbody><tr v-for="a in detail.allocations" :key="a.id">
          <td>{{ datum(a.booking_date) }}</td><td>{{ a.bank_description }}</td><td class="num">{{ euro(a.amount) }}</td>
          <td>{{ a.reversed_at ? `teruggedraaid: ${a.reversal_reason}` : 'toegewezen' }}</td>
          <td><button v-if="!a.reversed_at" class="danger" @click="reverse(a)">Terugdraaien</button></td>
        </tr></tbody>
      </table></div>
    </template>
  </div>

  <template v-else>
    <div class="row" style="margin-bottom: 12px"><button class="shrink" @click="showNew = !showNew">{{ showNew ? 'Annuleren' : 'Nieuwe factuur' }}</button></div>
    <form v-if="showNew" class="card" @submit.prevent="saveDraft">
      <h2>Nieuwe factuur (concept)</h2>
      <div class="field"><label for="cust">Klant</label>
        <select id="cust" v-model="draft.customerId" required><option value="" disabled>Kies een klant</option><option v-for="c in customers.filter((x) => !x.erased_at)" :key="c.id" :value="c.id">{{ c.name }}</option></select></div>
      <details class="field"><summary>Nieuwe klant toevoegen</summary>
        <div class="row"><div><label for="nc-name">Naam</label><input id="nc-name" v-model="newCustomer.name" /></div><div><label for="nc-adr">Adres</label><input id="nc-adr" v-model="newCustomer.addressLine" /></div></div>
        <div class="row"><div><label for="nc-pc">Postcode</label><input id="nc-pc" v-model="newCustomer.postalCode" /></div><div><label for="nc-city">Plaats</label><input id="nc-city" v-model="newCustomer.city" /></div>
          <div><label for="nc-btw">Btw-id (optioneel)</label><input id="nc-btw" v-model="newCustomer.vatNumber" /></div><button type="button" class="secondary shrink" @click="addCustomer">Klant opslaan</button></div>
      </details>
      <div class="row"><div class="field"><label for="idate">Factuurdatum</label><input id="idate" v-model="draft.invoiceDate" type="date" required /></div>
        <div class="field"><label for="sdate">Leverdatum</label><input id="sdate" v-model="draft.supplyDate" type="date" required /></div></div>
      <fieldset v-for="(l, i) in draft.lines" :key="i" class="card"><legend>Regel {{ i + 1 }}</legend>
        <ProductPicker :id="`product${i}`" :products="products" :line="l" />
        <div class="field"><label :for="`desc${i}`">Omschrijving</label><input :id="`desc${i}`" v-model="l.description" required /></div>
        <div class="row"><div><label :for="`qty${i}`">Aantal</label><input :id="`qty${i}`" v-model="l.quantity" inputmode="decimal" required /></div>
          <div><label :for="`price${i}`">Prijs per stuk (excl. btw)</label><input :id="`price${i}`" v-model="l.unitPrice" inputmode="decimal" required /></div>
          <div><label :for="`vat${i}`">Btw</label><select :id="`vat${i}`" v-model="l.vatCode">
            <option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}{{ t.enabled ? '' : ' – nog niet beschikbaar' }}</option></select></div>
          <div><label :for="`cc${i}`">Kostenplaats</label><select :id="`cc${i}`" v-model="l.costCentre"><option value="">Standaard</option>
            <option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.code" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
          <TurnoverAccount :id="`rev${i}`" :accounts="accounts" :line="l" /></div>
      </fieldset>
      <div class="row"><button type="button" class="secondary shrink" @click="draft.lines.push({ description: '', quantity: '1', unitPrice: '', vatCode: standardVat, costCentre: '', revenueAccount: '' })">Regel toevoegen</button></div>
      <ReverseChargeHint :lines="draft.lines" :treatments="treatments" />
      <p class="muted">Schatting: {{ euro(preview.net) }} + {{ euro(preview.vat) }} btw. Het definitieve bedrag wordt bij opslaan exact berekend.</p>
      <button type="submit">Concept opslaan</button>
    </form>
    <RecurringList />
    <div class="card table-wrap">
      <ListFilter :filter="filter" hint="Nummer, klant of bedrag" />
      <table>
        <thead><tr><th>Nummer</th><th>Klant</th><th>Datum</th><th>Vervalt</th><th class="num">Totaal</th><th class="num">Open</th><th>Status</th></tr></thead>
        <tbody><tr v-for="i in filter.shown" :key="i.id">
          <td><a :href="`#facturen/${i.id}`">{{ i.number ?? 'concept' }}</a></td><td>{{ i.customer_name }}</td><td>{{ datum(i.invoice_date) }}</td><td>{{ datum(i.due_date) }}</td>
          <td class="num">{{ euro(i.gross_total) }}</td><td class="num">{{ i.status === 'issued' && i.kind === 'invoice' ? euro(i.outstanding) : '' }}</td>
          <td><span :class="['badge', statusClass(i.display_status)]">{{ i.display_status }}</span>
            <span v-if="i.status === 'draft' && i.deadline?.state === 'late'" class="badge bad" :data-testid="`deadline-badge-${i.id}`"> termijn verstreken</span>
            <span v-else-if="i.status === 'draft' && i.deadline?.state === 'soon'" class="badge warn" :data-testid="`deadline-badge-${i.id}`"> uiterlijk {{ datum(i.deadline.deadline) }}</span></td></tr>
          <tr v-if="!list.length"><td colspan="7" class="muted">Nog geen facturen.</td></tr>
          <tr v-else-if="!filter.shown.length"><td colspan="7" class="muted">Geen facturen gevonden met dit filter.</td></tr></tbody>
      </table>
    </div>
  </template>
</template>
