<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import { api, ApiError, datum, euro, toDecimal } from '../api';

const accounts = ref<any[]>([]);
const items = ref<any[]>([]);
const preview = ref<any>(null);
const fileName = ref('');
const content = ref('');
const msg = ref<{ kind: string; text: string } | null>(null);
const open = ref<string | null>(null);
const suggestions = ref<any[]>([]);
const amounts = ref<Record<string, string>>({});
const rec = ref<any>(null);
const header = ref('');
const proposals = ref<any[]>([]);
const selected = ref<Record<string, boolean>>({});
const busy = ref(false);
const ledger = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const direct = reactive({ accountCode: '', costCentre: '', amount: '', description: '' });
const reason = ref('');

const formatLabel: Record<string, string> = { 'camt053-v1': 'CAMT.053', 'mt940-v1': 'MT940', 'boekhouding-csv-v1': 'CSV' };
const stateLabel: Record<string, string> = { unmatched: 'niet gekoppeld', partially_matched: 'deels gekoppeld', matched: 'gekoppeld', possible_duplicate: 'mogelijk dubbel', discarded: 'genegeerd' };
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  accounts.value = await api('GET', '/bank-accounts');
  items.value = await api('GET', '/bank-items');
  header.value = (await api('GET', '/api/v1/meta')).bankCsvHeader;
  if (accounts.value[0]) rec.value = await api('GET', `/bank-accounts/${accounts.value[0].id}/reconciliation`);
  proposals.value = await api('GET', '/bank-items/suggestions');
  selected.value = {};
  [ledger.value, costCentres.value] = await Promise.all([api('GET', '/accounts'), api('GET', '/cost-centres')]);
}
// Keep the first load so a file picked before it finishes waits for the bank account list.
let loaded: Promise<void> = Promise.resolve();
onMounted(() => { loaded = load(); });

async function pick(ev: Event) {
  const f = (ev.target as HTMLInputElement).files?.[0];
  if (!f) return;
  fileName.value = f.name; content.value = await f.text();
  msg.value = null;
  try {
    await loaded;
    if (!accounts.value[0]) { msg.value = { kind: 'error', text: 'Er is nog geen bankrekening ingesteld.' }; preview.value = null; return; }
    preview.value = await api('POST', '/bank-imports', { bankAccountId: accounts.value[0].id, fileName: f.name, content: content.value });
  } catch (e) { preview.value = null; fail(e); }
}
async function commit() {
  try {
    const r = await api('POST', `/bank-imports/${preview.value.importId}/commit`, {}, { idempotent: true });
    msg.value = { kind: 'ok', text: `${r.posted} transactie(s) verwerkt${r.heldForReview ? `, ${r.heldForReview} wacht(en) op beoordeling` : ''}.` };
    preview.value = null; await load();
  } catch (e) { fail(e); }
}
async function toggle(item: any) {
  if (open.value === item.id) { open.value = null; return; }
  open.value = item.id; reason.value = '';
  Object.assign(direct, { accountCode: '', costCentre: '', amount: item.unallocated.replace('.', ','), description: item.description });
  suggestions.value = await api('GET', `/bank-items/${item.id}/suggestions`);
  amounts.value = Object.fromEntries(suggestions.value.map((s) => [key(s), s.proposedAmount.replace('.', ',')]));
}
const key = (s: any): string => s.key ?? s.invoiceId ?? s.billId;
const kindLabel = (s: any) => s.kind === 'bill' ? 'Inkoopfactuur' : s.kind === 'refund' ? 'Terugbetaling factuur' : s.parts.length > 1 ? 'Facturen' : 'Factuur';
const badgeFor = (c: string) => (c === 'hoog' ? 'ok' : c === 'middel' ? 'warn' : '');
/** Books one confirmed proposal through the existing endpoints. A single item may get another amount than proposed. */
async function book(bankItemId: string, s: any, amount?: string) {
  const parts = s.parts.length === 1 && amount ? [{ ...s.parts[0], amount }] : s.parts;
  if (s.kind === 'bill') await api('POST', '/bill-payments', { bankItemId, payments: parts.map((p: any) => ({ billId: p.id, amount: p.amount })) }, { idempotent: true });
  else if (s.kind === 'refund') await api('POST', '/refunds', { bankItemId, invoiceId: parts[0].id, amount: parts[0].amount }, { idempotent: true });
  else await api('POST', '/bank-allocations', { bankItemId, allocations: parts.map((p: any) => ({ invoiceId: p.id, amount: p.amount })) }, { idempotent: true });
}
async function allocate(item: any, s: any) {
  try {
    await book(item.id, s, s.parts.length === 1 ? toDecimal(amounts.value[key(s)]) : undefined);
    msg.value = { kind: 'ok', text: s.kind === 'bill' ? `Betaling gekoppeld aan inkoopfactuur ${s.number}.` : s.kind === 'refund' ? `Terugbetaling gekoppeld aan factuur ${s.number}.` : `Betaling gekoppeld aan ${s.parts.length > 1 ? 'facturen' : 'factuur'} ${s.number}.` }; open.value = null; await load();
  } catch (e) { fail(e); }
}
const chosen = () => proposals.value.filter((p) => p.suggestion && selected.value[p.bankItemId]);
function selectHigh() {
  selected.value = Object.fromEntries(proposals.value.filter((p) => p.suggestion?.confidence === 'hoog').map((p) => [p.bankItemId, true]));
}
/** Confirms the ticked proposals one by one; each is its own booking, so one refusal does not stop the rest. */
async function confirmSelected() {
  const todo = chosen();
  if (!todo.length) return;
  busy.value = true;
  const failed: string[] = [];
  for (const p of todo) {
    try { await book(p.bankItemId, p.suggestion); }
    catch (e) { failed.push(`${p.suggestion.number}: ${e instanceof ApiError ? e.message : 'er ging iets mis'}`); }
  }
  busy.value = false;
  const done = todo.length - failed.length;
  msg.value = failed.length
    ? { kind: 'error', text: `${done} koppeling(en) bevestigd, ${failed.length} niet: ${failed.join('; ')}` }
    : { kind: 'ok', text: `${done} koppeling(en) bevestigd.` };
  await load();
}
const needsCostCentre = () => ['expense', 'revenue'].includes(ledger.value.find((a) => a.code === direct.accountCode)?.type);
/** Books a line without an invoice or bill straight to a ledger account. */
async function bookDirect(item: any) {
  if (!direct.accountCode) { msg.value = { kind: 'error', text: 'Kies eerst een grootboekrekening.' }; return; }
  try {
    const body: any = { bankItemId: item.id, accountCode: direct.accountCode, amount: toDecimal(direct.amount), description: direct.description };
    if (needsCostCentre() && direct.costCentre) body.costCentre = direct.costCentre;
    await api('POST', '/bank-bookings', body, { idempotent: true });
    msg.value = { kind: 'ok', text: `Bankregel geboekt op ${direct.accountCode}.` }; open.value = null; await load();
  } catch (e) { fail(e); }
}
async function reverseBooking(b: any) {
  if (reason.value.trim().length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  try {
    await api('POST', `/bank-bookings/${b.id}/reverse`, { reason: reason.value.trim() }, { idempotent: true });
    msg.value = { kind: 'ok', text: 'Boeking teruggedraaid.' }; open.value = null; await load();
  } catch (e) { fail(e); }
}
async function resolve(item: any, decision: 'distinct' | 'discard') {
  try { await api('POST', `/bank-items/${item.id}/resolve`, { decision }, { idempotent: true }); await load(); } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Bank</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card">
    <h2>Afschrift inlezen</h2>
    <p class="hint">Download bij je bank een afschrift als <strong>CAMT.053</strong> (XML) of <strong>MT940</strong>, of gebruik ons CSV-sjabloon met de kolommen <code>{{ header }}</code> (datum dd-mm-jjjj, bedrag met komma, negatief voor afschrijvingen).</p>
    <label for="csv">Afschrift (CAMT.053, MT940 of CSV)</label>
    <input id="csv" type="file" accept=".xml,.csv,.sta,.940,.txt,.mt940,text/csv,text/xml,application/xml,text/plain" @change="pick" />
    <template v-if="preview">
      <h2>Voorbeeld: {{ fileName }} <span v-if="preview.format" class="badge">{{ formatLabel[preview.format] ?? preview.format }}</span></h2>
      <div v-if="preview.errors.length" class="alert error" role="alert">
        <p>Het bestand bevat fouten en is niet ingelezen. Pas het bestand aan en probeer opnieuw.</p>
        <ul><li v-for="(e, n) in preview.errors" :key="n"><template v-if="e.rowNo">Regel {{ e.rowNo }}: </template>{{ e.message }}</li></ul>
      </div>
      <div class="table-wrap"><table>
        <thead><tr><th>Datum</th><th>Tegenpartij</th><th>Omschrijving</th><th class="num">Bedrag</th><th>Controle</th></tr></thead>
        <tbody><tr v-for="r in preview.rows" :key="r.rowNo"><td>{{ datum(r.bookingDate) }}</td><td>{{ r.counterpartyName }}</td><td>{{ r.description }}</td>
          <td class="num">{{ euro(r.amount) }}</td><td><span v-if="r.possibleDuplicate" class="badge warn">al eerder ingelezen?</span></td></tr></tbody>
      </table></div>
      <button v-if="preview.importId" style="margin-top: 12px" @click="commit">{{ preview.rows.length }} regel(s) verwerken</button>
    </template>
  </div>

  <div v-if="rec" class="card grid">
    <div class="kpi"><div class="label">Saldo volgens afschriften</div><div class="value">{{ euro(rec.statementTotal) }}</div></div>
    <div class="kpi"><div class="label">Saldo grootboek bank</div><div class="value">{{ euro(rec.ledgerBalance) }}</div></div>
    <div class="kpi"><div class="label">Nog te verwerken (kruisposten)</div><div class="value">{{ euro(rec.unresolvedClearing) }}</div></div>
  </div>

  <div v-if="proposals.some((p) => p.suggestion)" class="card table-wrap" data-testid="voorstellen">
    <h2>Voorstellen om te koppelen</h2>
    <p class="hint">We zoeken bij elke bankregel de openstaande factuur die er het best bij past: op factuurnummer in de omschrijving, het bedrag, het IBAN van eerdere betalingen en de naam. Er wordt niets geboekt tot je een voorstel bevestigt.</p>
    <table>
      <thead><tr><th><span class="sr-only">Kiezen</span></th><th>Datum</th><th>Tegenpartij</th><th>Omschrijving</th><th class="num">Bedrag</th><th>Voorstel</th><th>Zekerheid</th></tr></thead>
      <tbody>
        <tr v-for="p in proposals.filter((x) => x.suggestion)" :key="p.bankItemId">
          <td><input :id="`kies-${p.bankItemId}`" v-model="selected[p.bankItemId]" type="checkbox" :aria-label="`Voorstel ${p.suggestion.number} kiezen`" /></td>
          <td>{{ datum(p.bookingDate) }}</td><td>{{ p.counterpartyName }}</td><td>{{ p.description }}</td><td class="num">{{ euro(p.amount) }}</td>
          <td>
            <strong>{{ kindLabel(p.suggestion) }} {{ p.suggestion.number }}</strong> – {{ p.suggestion.customerName ?? p.suggestion.supplierName }} · {{ euro(p.suggestion.proposedAmount) }}
            <details><summary>Waarom?</summary><ul><li v-for="r in p.suggestion.reasons" :key="r">{{ r }}</li></ul></details>
          </td>
          <td><span :class="['badge', badgeFor(p.suggestion.confidence)]">{{ p.suggestion.confidence }}</span></td>
        </tr>
      </tbody>
    </table>
    <div class="row" style="margin-top: 12px">
      <button class="secondary shrink" @click="selectHigh">Selecteer alle met hoge zekerheid</button>
      <button class="shrink" :disabled="busy || !chosen().length" @click="confirmSelected">{{ chosen().length }} geselecteerde koppeling(en) bevestigen</button>
    </div>
  </div>

  <div class="card table-wrap" data-testid="transacties">
    <h2>Transacties</h2>
    <table>
      <thead><tr><th>Datum</th><th>Tegenpartij</th><th>Omschrijving</th><th class="num">Bedrag</th><th class="num">Nog te koppelen</th><th>Status</th><th></th></tr></thead>
      <tbody>
        <template v-for="i in items" :key="i.id">
          <tr>
            <td>{{ datum(i.booking_date) }}</td><td>{{ i.counterparty_name }}</td><td>{{ i.description }}</td><td class="num">{{ euro(i.amount) }}</td>
            <td class="num">{{ i.review_status === 'posted' ? euro(i.unallocated) : '' }}</td>
            <td><span :class="['badge', i.match_state === 'matched' ? 'ok' : 'warn']">{{ stateLabel[i.match_state] }}</span></td>
            <td>
              <button v-if="i.review_status === 'posted' && i.match_state !== 'matched'" class="secondary" :aria-expanded="open === i.id" @click="toggle(i)">Koppelen</button>
              <button v-else-if="i.bookings.length" class="secondary" :aria-expanded="open === i.id" @click="toggle(i)">Boeking bekijken</button>
              <template v-if="i.review_status === 'possible_duplicate'">
                <button class="secondary" @click="resolve(i, 'distinct')">Is een aparte transactie</button>
                <button class="danger" @click="resolve(i, 'discard')">Negeren</button>
              </template>
            </td>
          </tr>
          <tr v-if="open === i.id"><td colspan="7">
            <p v-if="!suggestions.length && i.match_state !== 'matched'" class="muted">Geen passende openstaande facturen gevonden. Hoort er geen factuur bij? Boek de regel dan hieronder direct.</p>
            <div v-for="s in suggestions" :key="key(s)" class="card">
              <strong>{{ kindLabel(s) }} {{ s.number }} – {{ s.customerName ?? s.supplierName }}</strong> · open {{ euro(s.outstanding) }} · zekerheid: <span :class="['badge', badgeFor(s.confidence)]">{{ s.confidence }}</span>
              <ul><li v-for="r in s.reasons" :key="r">{{ r }}</li></ul>
              <div v-if="s.parts.length > 1" class="row"><p>Verdeling: <span v-for="(pt, n) in s.parts" :key="pt.id">{{ n ? ', ' : '' }}{{ pt.number }} {{ euro(pt.amount) }}</span></p>
                <button class="shrink" @click="allocate(i, s)">Bevestig koppeling</button></div>
              <div v-else class="row"><div><label :for="`amt-${key(s)}`">Bedrag toewijzen</label><input :id="`amt-${key(s)}`" v-model="amounts[key(s)]" inputmode="decimal" /></div>
                <button class="shrink" @click="allocate(i, s)">Bevestig koppeling</button></div>
            </div>
            <div v-if="i.match_state !== 'matched'" class="card" data-testid="direct-boeken">
              <strong>Zonder factuur boeken</strong>
              <p class="hint">Voor bankkosten, rente, privé-opnamen of -stortingen en btw die je aan de Belastingdienst betaalt of terugkrijgt. Er wordt geen btw geboekt: staat er btw op de bon, voer hem dan in via Inkoop, zodat je de btw kunt aftrekken.</p>
              <div class="row">
                <div><label for="direct-rekening">Grootboekrekening</label>
                  <select id="direct-rekening" v-model="direct.accountCode"><option value="" disabled>Kies een rekening</option>
                    <option v-for="a in ledger.filter((x) => x.bank_bookable)" :key="a.code" :value="a.code">{{ a.code }} {{ a.name }}</option></select></div>
                <div v-if="needsCostCentre()"><label for="direct-kostenplaats">Kostenplaats</label>
                  <select id="direct-kostenplaats" v-model="direct.costCentre"><option value="">Standaard</option>
                    <option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.id" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
                <div><label for="direct-bedrag">Bedrag boeken</label><input id="direct-bedrag" v-model="direct.amount" inputmode="decimal" /></div>
                <div><label for="direct-omschrijving">Omschrijving</label><input id="direct-omschrijving" v-model="direct.description" maxlength="200" /></div>
                <button class="shrink" @click="bookDirect(i)">Bankregel boeken</button>
              </div>
            </div>
            <div v-if="i.bookings.length" class="card" data-testid="boekingen">
              <strong>Boekingen zonder factuur</strong>
              <ul><li v-for="b in i.bookings" :key="b.id">
                {{ b.account_code }} {{ b.account_name }}<template v-if="b.cost_centre"> ({{ b.cost_centre }})</template> · {{ euro(b.amount) }} · {{ b.description }}
                <span v-if="b.reversed_at" class="muted">– teruggedraaid: {{ b.reversal_reason }}</span>
                <button v-else class="danger" @click="reverseBooking(b)">Terugdraaien</button>
              </li></ul>
              <template v-if="i.bookings.some((b: any) => !b.reversed_at)"><label for="direct-reden">Reden voor terugdraaien</label><input id="direct-reden" v-model="reason" /></template>
            </div>
          </td></tr>
        </template>
        <tr v-if="!items.length"><td colspan="7" class="muted">Nog geen transacties.</td></tr>
      </tbody>
    </table>
  </div>
</template>
