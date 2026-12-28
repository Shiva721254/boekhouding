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
import { useListFilter } from '../listFilter';

const props = defineProps<{ route: string }>();
const list = ref<any[]>([]);
const filter = useListFilter('quotes', list, { text: ['number', 'customer_name'], date: 'quote_date', amount: 'gross_total' });
const customers = ref<any[]>([]);
const treatments = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const products = ref<any[]>([]);
const accounts = ref<any[]>([]);
const detail = ref<any>(null);
const msg = ref<{ kind: string; text: string } | null>(null);
const busy = ref(false);
const canPost = computed(() => session.role !== 'viewer');
const canDecide = computed(() => detail.value && detail.value.status !== 'draft' && !detail.value.invoice_id && canPost.value);
const canMail = computed(() => detail.value?.display_status === 'definitief' && canPost.value);
const isDraft = computed(() => detail.value?.status === 'draft' && canPost.value);

const emptyLine = () => ({ description: '', quantity: '1', unitPrice: '', vatCode: standardVat.value, costCentre: '', revenueAccount: '' });
const formOpen = ref(false);
const form = reactive({ customerId: '', quoteDate: today(), validUntil: '', lines: [emptyLine()] });
const confirming = ref<'' | 'delete' | 'final' | 'mail'>('');

const statusClass = (s: string) => (({ geaccepteerd: 'ok', verlopen: 'warn', afgewezen: 'bad' } as Record<string, string>)[s] ?? '');
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message + (e.detail?.problems ? ' ' + e.detail.problems.join(' ') : '') : 'Er ging iets mis.' }; };
/** Runs one action at a time, so a double click cannot start it twice. */
async function act(work: () => Promise<void>) {
  if (busy.value) return;
  busy.value = true;
  msg.value = null;
  try { await work(); } catch (e) { fail(e); } finally { busy.value = false; }
}

async function load() {
  const id = props.route.split('/')[1];
  [list.value, customers.value, costCentres.value, products.value, accounts.value, treatments.value] = await Promise.all([api('GET', '/quotes'), api('GET', '/customers'), api('GET', '/cost-centres'), api('GET', '/products'), api('GET', '/accounts'), loadTreatments('forSales')]);
  detail.value = id ? await api('GET', `/quotes/${id}`) : null;
}
onMounted(() => {
  if (nextMsg) { msg.value = nextMsg; nextMsg = null; }
  load().catch(fail);
});

const tidy = (v: string, decimals: number) => {
  const [i, f = ''] = String(v).split('.');
  const kept = f.replace(/0+$/, '').padEnd(decimals, '0');
  return (kept ? `${i},${kept}` : i);
};
function startNew() {
  Object.assign(form, { customerId: '', quoteDate: today(), validUntil: '', lines: [emptyLine()] });
  formOpen.value = true;
}
function startEdit() {
  const d = detail.value;
  Object.assign(form, {
    customerId: d.customer_id, quoteDate: d.quote_date, validUntil: d.valid_until,
    lines: d.lines.map((l: any) => ({ description: l.description, quantity: tidy(l.quantity, 0), unitPrice: tidy(l.unit_price, 2), vatCode: l.vat_code, costCentre: l.cost_centre ?? '', revenueAccount: l.revenue_account === '8000' ? '' : l.revenue_account ?? '' })),
  });
  confirming.value = '';
  formOpen.value = true;
}
const version = () => ({ 'if-match': `"${detail.value.version}"` });
const save = () => act(async () => {
  const body = { ...form, validUntil: form.validUntil || undefined, lines: form.lines.map((l) => ({ ...l, quantity: toDecimal(l.quantity), unitPrice: toDecimal(l.unitPrice), costCentre: l.costCentre || undefined, revenueAccount: l.revenueAccount || undefined })) };
  if (detail.value) {
    await api('PUT', `/quotes/${detail.value.id}`, body, { headers: version() });
    formOpen.value = false;
    await load();
    msg.value = { kind: 'ok', text: 'Offerte is opgeslagen.' };
  } else {
    const r = await api('POST', '/quotes', body);
    location.hash = `offertes/${r.id}`;
  }
});
const remove = () => act(async () => {
  await api('DELETE', `/quotes/${detail.value.id}`, undefined, { headers: version() });
  nextMsg = { kind: 'ok', text: 'Offerte is verwijderd.' };
  location.hash = 'offertes';
});
const finalize = () => act(async () => {
  const r = await api('POST', `/quotes/${detail.value.id}/finalize`, {}, { idempotent: true, headers: version() });
  confirming.value = '';
  await load();
  msg.value = { kind: 'ok', text: `Offerte ${r.number} is definitief. Verstuur hem nu naar de klant, of download de PDF.` };
});
// Sending happens in the background: look again until the message is sent or failed.
let poll: ReturnType<typeof setTimeout> | undefined;
onUnmounted(() => clearTimeout(poll));
async function refreshMails(id: string, tries: number) {
  try {
    const d = await api('GET', `/quotes/${id}`);
    if (detail.value?.id !== id) return;
    detail.value.emails = d.emails;
    if (tries > 0 && d.emails.some(pending)) poll = setTimeout(() => refreshMails(id, tries - 1), 2000);
  } catch { /* the list is refreshed the next time the page opens */ }
}
const sendMail = () => act(async () => {
  const { id, customer_email: to } = detail.value;
  await api('POST', `/quotes/${id}/email`, { to }, { idempotent: true });
  msg.value = { kind: 'ok', text: `De e-mail aan ${to} staat klaar en wordt nu verstuurd.` };
  confirming.value = '';
  clearTimeout(poll);
  await refreshMails(id, 45);
});
const decide = (accepted: boolean) => act(async () => {
  await api('POST', `/quotes/${detail.value.id}/${accepted ? 'accept' : 'decline'}`, {}, { headers: version() });
  await load();
  msg.value = { kind: 'ok', text: accepted ? 'Offerte is geaccepteerd. Je kunt er nu een conceptfactuur van maken.' : 'Offerte is afgewezen.' };
});
const toInvoice = () => act(async () => {
  const r = await api('POST', `/quotes/${detail.value.id}/invoice`, {}, { idempotent: true, headers: version() });
  location.hash = `facturen/${r.invoiceId}`;
});
</script>

<template>
  <h1>Offertes</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>

  <div v-if="detail && !formOpen" class="card" data-testid="quote-detail">
    <p><a href="#offertes">← Alle offertes</a></p>
    <h2>Offerte {{ detail.number ?? '(concept)' }} – {{ detail.customer_name }}</h2>
    <p><span :class="['badge', statusClass(detail.display_status)]" data-testid="quote-status">{{ detail.display_status }}</span>
      Offertedatum {{ datum(detail.quote_date) }} · geldig tot en met {{ datum(detail.valid_until) }}</p>
    <div class="table-wrap"><table>
      <thead><tr><th>Omschrijving</th><th class="num">Aantal</th><th class="num">Prijs</th><th>Btw</th><th>Kostenplaats</th><th class="num">Bedrag</th></tr></thead>
      <tbody><tr v-for="l in detail.lines" :key="l.line_no"><td>{{ l.description }}</td><td class="num">{{ tidy(l.quantity, 0) }}</td><td class="num">{{ euro(l.unit_price) }}</td><td>{{ vatLabel(l.vat_code) }}</td><td>{{ l.cost_centre }}</td><td class="num">{{ euro(l.net) }}</td></tr></tbody>
      <tfoot>
        <tr><td colspan="5">Subtotaal</td><td class="num">{{ euro(detail.net_total) }}</td></tr>
        <tr><td colspan="5">Btw</td><td class="num">{{ euro(detail.vat_total) }}</td></tr>
        <tr><td colspan="5">Totaal</td><td class="num" data-testid="quote-total">{{ euro(detail.gross_total) }}</td></tr>
      </tfoot>
    </table></div>
    <p class="muted">Een offerte wordt niet geboekt en telt niet mee in de omzet of de btw.</p>
    <p v-if="detail.invoice_id" data-testid="quote-invoice">Van deze offerte is een factuur gemaakt: <a :href="`#facturen/${detail.invoice_id}`">{{ detail.invoice_number ?? 'concept' }}</a>.</p>
    <div v-if="!confirming" class="row">
      <template v-if="isDraft">
        <button class="shrink" @click="confirming = 'final'">Offerte definitief maken</button>
        <button class="secondary shrink" @click="startEdit">Offerte bewerken</button>
        <button class="danger shrink" @click="confirming = 'delete'">Offerte verwijderen</button>
      </template>
      <button v-if="canMail && detail.customer_email" class="shrink" :disabled="detail.emails.some(pending)" @click="confirming = 'mail'">E-mailen naar klant</button>
      <template v-if="canDecide">
        <button v-if="detail.status === 'accepted'" class="shrink" :disabled="busy" @click="toInvoice">Conceptfactuur maken</button>
        <button v-if="detail.status !== 'accepted'" :class="['shrink', { secondary: canMail }]" :disabled="busy" @click="decide(true)">Klant heeft geaccepteerd</button>
        <button v-if="detail.status !== 'declined'" class="secondary shrink" :disabled="busy" @click="decide(false)">Klant heeft afgewezen</button>
      </template>
      <a v-if="detail.status !== 'draft'" class="btn secondary shrink" :href="`/api/v1/workspaces/${session.workspaceId}/quotes/${detail.id}/pdf`" target="_blank" rel="noopener">PDF bekijken</a>
    </div>
    <div v-else class="card" data-testid="quote-confirm">
      <template v-if="confirming === 'final'">
        <p>Deze offerte van <strong>{{ euro(detail.gross_total) }}</strong> definitief maken? De offerte krijgt een nummer en kan daarna niet meer worden gewijzigd.</p>
        <div class="row"><button class="shrink" :disabled="busy" @click="finalize">Ja, definitief maken</button><button class="secondary shrink" @click="confirming = ''">Annuleren</button></div>
      </template>
      <template v-else-if="confirming === 'mail'">
        <p>Offerte {{ detail.number }} als PDF versturen naar <strong>{{ detail.customer_email }}</strong>?<template v-if="detail.emails.some((m: any) => m.status === 'sent')"> Let op: deze is al eerder verstuurd.</template></p>
        <div class="row"><button class="shrink" :disabled="busy" @click="sendMail">Nu versturen</button><button class="secondary shrink" @click="confirming = ''">Annuleren</button></div>
      </template>
      <template v-else>
        <p>Deze offerte voor <strong>{{ detail.customer_name }}</strong> verwijderen? Dit kan niet ongedaan worden gemaakt.</p>
        <div class="row"><button class="danger shrink" :disabled="busy" @click="remove">Ja, verwijderen</button><button class="secondary shrink" @click="confirming = ''">Annuleren</button></div>
      </template>
    </div>
  </div>

  <div v-if="detail && !formOpen && (detail.emails.length || (canMail && !detail.customer_email))" class="card">
    <p v-if="canMail && !detail.customer_email" class="muted">Wil je deze offerte e-mailen? Vul eerst het e-mailadres van de klant in bij <a href="#relaties">Relaties</a>.</p>
    <template v-if="detail.emails.length">
      <h2>E-mails</h2>
      <ul data-testid="quote-emails"><li v-for="m in detail.emails" :key="m.id">{{ m.recipient }}: {{ mailStatus(m) }}</li></ul>
    </template>
  </div>

  <form v-if="formOpen" class="card" data-testid="quote-form" @submit.prevent="save">
    <h2>{{ detail ? 'Offerte bewerken' : 'Nieuwe offerte' }}</h2>
    <div class="field"><label for="q-cust">Klant</label>
      <select id="q-cust" v-model="form.customerId" required><option value="" disabled>Kies een klant</option><option v-for="c in customers.filter((x) => !x.erased_at)" :key="c.id" :value="c.id">{{ c.name }}</option></select>
      <div class="hint">Nieuwe klant? Voeg die eerst toe bij <a href="#relaties">Relaties</a>.</div></div>
    <div class="row">
      <div class="field"><label for="q-date">Offertedatum</label><input id="q-date" v-model="form.quoteDate" type="date" required /></div>
      <div class="field"><label for="q-until">Geldig tot en met</label><input id="q-until" v-model="form.validUntil" type="date" :min="form.quoteDate" /><div class="hint">Leeg: 30 dagen na de offertedatum.</div></div>
    </div>
    <fieldset v-for="(l, i) in form.lines" :key="i" class="card"><legend>Regel {{ i + 1 }}</legend>
      <ProductPicker :id="`q-product${i}`" :products="products" :line="l" />
      <div class="field"><label :for="`q-desc${i}`">Omschrijving</label><input :id="`q-desc${i}`" v-model="l.description" required /></div>
      <div class="row">
        <div><label :for="`q-qty${i}`">Aantal</label><input :id="`q-qty${i}`" v-model="l.quantity" inputmode="decimal" required /></div>
        <div><label :for="`q-price${i}`">Prijs per stuk (excl. btw)</label><input :id="`q-price${i}`" v-model="l.unitPrice" inputmode="decimal" required /></div>
        <div><label :for="`q-vat${i}`">Btw</label><select :id="`q-vat${i}`" v-model="l.vatCode">
          <option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}{{ t.enabled ? '' : ' – nog niet beschikbaar' }}</option></select></div>
        <div><label :for="`q-cc${i}`">Kostenplaats</label><select :id="`q-cc${i}`" v-model="l.costCentre"><option value="">Standaard</option>
          <option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.code" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
        <TurnoverAccount :id="`q-rev${i}`" :accounts="accounts" :line="l" />
        <button v-if="form.lines.length > 1" type="button" class="secondary shrink" @click="form.lines.splice(i, 1)">Verwijderen</button>
      </div>
    </fieldset>
    <ReverseChargeHint :lines="form.lines" :treatments="treatments" />
    <div class="row">
      <button type="button" class="secondary shrink" @click="form.lines.push(emptyLine())">Regel toevoegen</button>
      <button type="submit" class="shrink" :disabled="busy">Offerte opslaan</button>
      <button type="button" class="secondary shrink" @click="formOpen = false">Annuleren</button>
    </div>
  </form>

  <template v-if="!detail && !formOpen">
    <div v-if="canPost" class="row" style="margin-bottom: 12px"><button class="shrink" @click="startNew">Nieuwe offerte</button></div>
    <div class="card table-wrap"><ListFilter :filter="filter" hint="Nummer, klant of bedrag" /><table>
      <thead><tr><th>Nummer</th><th>Klant</th><th>Datum</th><th>Geldig tot en met</th><th class="num">Totaal</th><th>Status</th></tr></thead>
      <tbody>
        <tr v-for="q in filter.shown" :key="q.id"><td><a :href="`#offertes/${q.id}`">{{ q.number ?? 'concept' }}</a></td><td>{{ q.customer_name }}</td><td>{{ datum(q.quote_date) }}</td><td>{{ datum(q.valid_until) }}</td>
          <td class="num">{{ euro(q.gross_total) }}</td><td><span :class="['badge', statusClass(q.display_status)]">{{ q.display_status }}</span></td></tr>
        <tr v-if="!list.length"><td colspan="6" class="muted">Nog geen offertes.</td></tr>
        <tr v-else-if="!filter.shown.length"><td colspan="6" class="muted">Geen offertes gevonden met dit filter.</td></tr>
      </tbody>
    </table></div>
  </template>
</template>
