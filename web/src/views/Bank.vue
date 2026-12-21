<script setup lang="ts">
import { onMounted, ref } from 'vue';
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

const formatLabel: Record<string, string> = { 'camt053-v1': 'CAMT.053', 'mt940-v1': 'MT940', 'boekhouding-csv-v1': 'CSV' };
const stateLabel: Record<string, string> = { unmatched: 'niet gekoppeld', partially_matched: 'deels gekoppeld', matched: 'gekoppeld', possible_duplicate: 'mogelijk dubbel', discarded: 'genegeerd' };
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  accounts.value = await api('GET', '/bank-accounts');
  items.value = await api('GET', '/bank-items');
  header.value = (await api('GET', '/api/v1/meta')).bankCsvHeader;
  if (accounts.value[0]) rec.value = await api('GET', `/bank-accounts/${accounts.value[0].id}/reconciliation`);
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
  open.value = item.id;
  suggestions.value = await api('GET', `/bank-items/${item.id}/suggestions`);
  amounts.value = Object.fromEntries(suggestions.value.map((s) => [key(s), s.proposedAmount.replace('.', ',')]));
}
const key = (s: any): string => s.invoiceId ?? s.billId;
async function allocate(item: any, s: any) {
  try {
    const amount = toDecimal(amounts.value[key(s)]);
    if (s.kind === 'bill') await api('POST', '/bill-payments', { bankItemId: item.id, payments: [{ billId: s.billId, amount }] }, { idempotent: true });
    else if (s.kind === 'refund') await api('POST', '/refunds', { bankItemId: item.id, invoiceId: s.invoiceId, amount }, { idempotent: true });
    else await api('POST', '/bank-allocations', { bankItemId: item.id, allocations: [{ invoiceId: s.invoiceId, amount }] }, { idempotent: true });
    msg.value = { kind: 'ok', text: s.kind === 'bill' ? `Betaling gekoppeld aan inkoopfactuur ${s.number}.` : s.kind === 'refund' ? `Terugbetaling gekoppeld aan factuur ${s.number}.` : `Betaling gekoppeld aan factuur ${s.number}.` }; open.value = null; await load();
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

  <div class="card table-wrap">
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
              <template v-if="i.review_status === 'possible_duplicate'">
                <button class="secondary" @click="resolve(i, 'distinct')">Is een aparte transactie</button>
                <button class="danger" @click="resolve(i, 'discard')">Negeren</button>
              </template>
            </td>
          </tr>
          <tr v-if="open === i.id"><td colspan="7">
            <p v-if="!suggestions.length" class="muted">Geen passende openstaande facturen gevonden. Het bedrag blijft op kruisposten staan.</p>
            <div v-for="s in suggestions" :key="key(s)" class="card">
              <strong>{{ s.kind === 'bill' ? 'Inkoopfactuur' : s.kind === 'refund' ? 'Terugbetaling factuur' : 'Factuur' }} {{ s.number }} – {{ s.customerName ?? s.supplierName }}</strong> · open {{ euro(s.outstanding) }} · zekerheid: <span class="badge">{{ s.confidence }}</span>
              <ul><li v-for="r in s.reasons" :key="r">{{ r }}</li></ul>
              <div class="row"><div><label :for="`amt-${key(s)}`">Bedrag toewijzen</label><input :id="`amt-${key(s)}`" v-model="amounts[key(s)]" inputmode="decimal" /></div>
                <button class="shrink" @click="allocate(i, s)">Bevestig koppeling</button></div>
            </div>
          </td></tr>
        </template>
        <tr v-if="!items.length"><td colspan="7" class="muted">Nog geen transacties.</td></tr>
      </tbody>
    </table>
  </div>
</template>
