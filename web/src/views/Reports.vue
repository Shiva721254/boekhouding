<script setup lang="ts">
import { onMounted, ref, watch } from 'vue';
import { api, datum, euro, today } from '../api';
import { loadTreatments, vatLabel } from '../vat';
import VatReturns from './VatReturns.vue';

const tab = ref('proefbalans');
const from = ref(`${today().slice(0, 4)}-01-01`);
const to = ref(today());
const data = ref<any>(null);
const tabs = [['proefbalans', 'Proefbalans'], ['wv', 'Winst en verlies'], ['kp', 'Per kostenplaats'], ['balans', 'Balans'], ['vermogen', 'Privé en vermogen'], ['debiteuren', 'Debiteuren'], ['crediteuren', 'Crediteuren'], ['btw', 'Btw'], ['grootboek', 'Grootboek'], ['export', 'Export']];

// Without emptying the page first, so the message about what changed stays visible.
async function refreshVat() { data.value = await api('GET', `/reports/vat?from=${from.value}&to=${to.value}`); }

async function load() {
  const p = `from=${from.value}&to=${to.value}`;
  data.value = null;
  const loaders: Record<string, () => Promise<any>> = {
    proefbalans: () => api('GET', `/reports/trial-balance?${p}`), wv: () => api('GET', `/reports/profit-and-loss?${p}`),
    kp: () => api('GET', `/reports/profit-and-loss-by-cost-centre?${p}`),
    balans: () => api('GET', `/reports/balance-sheet?asOf=${to.value}`), vermogen: () => api('GET', `/reports/equity?${p}`), debiteuren: () => api('GET', `/reports/receivables-ageing?asOf=${to.value}`),
    crediteuren: () => api('GET', `/reports/payables-ageing?asOf=${to.value}`),
    btw: () => api('GET', `/reports/vat?${p}`), grootboek: () => api('GET', `/reports/general-ledger?${p}`), export: async () => ({}),
  };
  data.value = (await loaders[tab.value]?.()) ?? null;
}
onMounted(() => { load(); loadTreatments('forSales'); });
watch([tab, from, to], load);

async function download() {
  const r = await api('POST', '/exports', { from: from.value, to: to.value });
  for (const [name, content] of Object.entries<string>({ ...r.files, 'manifest.json': JSON.stringify(r.manifest, null, 2) })) {
    const a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([content], { type: name.endsWith('.json') ? 'application/json' : 'text/csv;charset=utf-8' }));
    a.download = name; a.click(); URL.revokeObjectURL(a.href);
  }
  data.value = { manifest: r.manifest };
}
const ok = (b: boolean) => (b ? 'Sluit aan' : 'Sluit NIET aan');
</script>

<template>
  <h1>Rapporten</h1>
  <div class="row card">
    <div><label for="from">Van</label><input id="from" v-model="from" type="date" /></div>
    <div><label for="to">Tot en met (of per datum)</label><input id="to" v-model="to" type="date" /></div>
  </div>
  <div class="tabs" role="tablist" aria-label="Rapport">
    <button v-for="[k, l] in tabs" :key="k" role="tab" :aria-selected="tab === k" @click="tab = k">{{ l }}</button>
  </div>
  <div v-if="data" class="card table-wrap" role="tabpanel">
    <p class="muted">Bron: geboekt grootboek, t/m boeking {{ data.ledgerCutoff }}.</p>
    <template v-if="tab === 'proefbalans'">
      <table><thead><tr><th>Rekening</th><th class="num">Begin</th><th class="num">Debet</th><th class="num">Credit</th><th class="num">Eind</th></tr></thead>
        <tbody><tr v-for="r in data.rows" :key="r.code"><td>{{ r.code }} {{ r.name }}</td><td class="num">{{ euro(r.opening) }}</td><td class="num">{{ euro(r.debit) }}</td><td class="num">{{ euro(r.credit) }}</td><td class="num">{{ euro(r.closing) }}</td></tr></tbody>
        <tfoot><tr><td>Totaal</td><td></td><td class="num">{{ euro(data.totals.debit) }}</td><td class="num">{{ euro(data.totals.credit) }}</td><td>{{ ok(data.balanced) }}</td></tr></tfoot></table>
    </template>
    <template v-else-if="tab === 'wv'">
      <table><tbody><tr v-for="r in data.rows" :key="r.code"><td>{{ r.code }} {{ r.name }}</td><td class="num">{{ euro(r.amount) }}</td></tr></tbody>
        <tfoot><tr><td>Opbrengsten</td><td class="num">{{ euro(data.revenue) }}</td></tr><tr><td>Kosten</td><td class="num">{{ euro(data.expenses) }}</td></tr><tr><td>Resultaat</td><td class="num">{{ euro(data.result) }}</td></tr></tfoot></table>
    </template>
    <template v-else-if="tab === 'kp'">
      <table><thead><tr><th>Kostenplaats</th><th class="num">Opbrengsten</th><th class="num">Kosten</th><th class="num">Resultaat</th></tr></thead>
        <tbody><tr v-for="r in data.rows" :key="r.code ?? '-'"><td>{{ r.code ? `${r.code} ${r.name}` : r.name }}</td><td class="num">{{ euro(r.revenue) }}</td><td class="num">{{ euro(r.expenses) }}</td><td class="num">{{ euro(r.result) }}</td></tr></tbody>
        <tfoot><tr><td>Totaal</td><td class="num">{{ euro(data.revenue) }}</td><td class="num">{{ euro(data.expenses) }}</td><td class="num">{{ euro(data.result) }}</td></tr></tfoot></table>
    </template>
    <template v-else-if="tab === 'balans'">
      <div class="grid">
        <div><h2>Activa</h2><table><tbody><tr v-for="r in data.assets" :key="r.code"><td>{{ r.name }}</td><td class="num">{{ euro(r.amount) }}</td></tr></tbody><tfoot><tr><td>Totaal</td><td class="num">{{ euro(data.totals.assets) }}</td></tr></tfoot></table></div>
        <div><h2>Passiva</h2><table><tbody><tr v-for="r in [...data.liabilities, ...data.equity]" :key="r.code"><td>{{ r.name }}</td><td class="num">{{ euro(r.amount) }}</td></tr>
          <tr><td>Resultaat lopend jaar</td><td class="num">{{ euro(data.currentResult) }}</td></tr></tbody></table></div>
      </div>
      <p>Controle: {{ ok(data.balanced) }}</p>
    </template>
    <template v-else-if="tab === 'vermogen'">
      <p class="muted">Voor de aangifte inkomstenbelasting van een eenmanszaak. Kies een heel kalenderjaar. Je neemt de bedragen zelf over in de aangifte.</p>
      <table data-testid="equity"><tbody>
        <tr><td>Eigen vermogen aan het einde</td><td class="num">{{ euro(data.end) }}</td></tr>
        <tr><td>Privéopnamen: erbij</td><td class="num">{{ euro(data.withdrawals) }}</td></tr>
        <tr><td>Eigen vermogen aan het begin: eraf</td><td class="num">{{ euro(data.start) }}</td></tr>
        <tr><td>Privéstortingen: eraf</td><td class="num">{{ euro(data.deposits) }}</td></tr></tbody>
        <tfoot><tr><td>Resultaat</td><td class="num">{{ euro(data.result) }}</td></tr></tfoot></table>
      <p>Controle met winst en verlies: {{ ok(data.reconciled) }}</p>
      <p v-if="!data.reconciled" class="alert warn">Er is ook geboekt op een andere vermogensrekening dan 0510. Bespreek met je boekhouder of dat een opname of een storting is.</p>
    </template>
    <template v-else-if="tab === 'debiteuren'">
      <table><thead><tr><th>Factuur</th><th>Klant</th><th>Vervaldatum</th><th class="num">Open</th><th>Ouderdom</th></tr></thead>
        <tbody><tr v-for="r in data.rows" :key="r.id"><td><a :href="`#facturen/${r.id}`">{{ r.number }}</a></td><td>{{ r.customer_name }}</td><td>{{ datum(r.due_date) }}</td><td class="num">{{ euro(r.outstanding) }}</td><td>{{ r.bucket }}</td></tr></tbody>
        <tfoot><tr><td colspan="3">Totaal (grootboek debiteuren: {{ euro(data.controlAccountBalance) }} – {{ ok(data.reconciled) }})</td><td class="num">{{ euro(data.total) }}</td><td></td></tr></tfoot></table>
    </template>
    <template v-else-if="tab === 'crediteuren'">
      <p v-if="!data.rows.length">Op deze datum staat er niets open bij leveranciers.</p>
      <template v-else>
        <h2>Per leverancier</h2>
        <table data-testid="payables-suppliers"><thead><tr><th>Leverancier</th><th class="num">Nog te betalen</th></tr></thead>
          <tbody><tr v-for="s in data.suppliers" :key="s.supplier_name"><td>{{ s.supplier_name }}</td><td class="num">{{ euro(s.outstanding) }}</td></tr></tbody></table>
        <h2>Per ouderdom</h2>
        <table><thead><tr><th v-for="(_, b) in data.buckets" :key="b" class="num">{{ b }}</th></tr></thead>
          <tbody><tr><td v-for="(v, b) in data.buckets" :key="b" class="num">{{ euro(v) }}</td></tr></tbody></table>
        <h2>Per factuur</h2>
      </template>
      <table data-testid="payables-bills"><thead><tr><th>Factuur</th><th>Leverancier</th><th>Vervaldatum</th><th class="num">Open</th><th>Ouderdom</th></tr></thead>
        <tbody><tr v-for="r in data.rows" :key="r.id"><td>{{ r.supplier_reference }}</td><td>{{ r.supplier_name }}</td><td>{{ datum(r.due_date) }}</td><td class="num">{{ euro(r.outstanding) }}</td><td>{{ r.bucket }}</td></tr></tbody>
        <tfoot><tr><td colspan="3">Totaal (grootboek crediteuren: {{ euro(data.controlAccountBalance) }} – {{ ok(data.reconciled) }})</td><td class="num">{{ euro(data.total) }}</td><td></td></tr></tfoot></table>
    </template>
    <template v-else-if="tab === 'btw'">
      <div class="alert info">{{ data.note }} Basis: {{ data.basis }}.</div>
      <p v-if="Number(data.waitingVat) !== 0" data-testid="waiting-vat">Btw op facturen die op {{ datum(data.to) }} nog niet waren betaald: <strong>{{ euro(data.waitingVat) }}</strong>. Die geef je pas aan als de klant betaalt.</p>
      <h2>In te vullen op de aangifte</h2>
      <table data-testid="vat-return"><thead><tr><th>Rubriek</th><th class="num">Omzet (hele euro's)</th><th class="num">Btw (hele euro's)</th><th class="num">Btw exact</th></tr></thead>
        <tbody><tr v-for="b in data.boxes" :key="b.rubric"><td>{{ b.rubric }}</td><td class="num">{{ b.baseWholeEuros ?? '' }}</td><td class="num">{{ b.vatWholeEuros }}</td><td class="num">{{ euro(b.vat) }}</td></tr></tbody>
        <tfoot><tr><td colspan="2">{{ Number(data.payableWholeEuros) < 0 ? 'Terug te vragen' : 'Te betalen' }}</td><td class="num">{{ data.payableWholeEuros.replace('-', '') }}</td><td class="num">{{ euro(data.netPayable) }}</td></tr></tfoot></table>
      <p class="muted">Afgerond in het voordeel van de onderneming, zoals de Belastingdienst toestaat: verschuldigde btw naar beneden, voorbelasting naar boven.</p>
      <template v-if="data.icp.length">
        <h2>Opgaaf ICP: diensten aan ondernemers in andere EU-landen</h2>
        <table data-testid="icp"><thead><tr><th>Btw-id</th><th>Klant</th><th class="num">Diensten</th></tr></thead>
          <tbody><tr v-for="r in data.icp" :key="r.vat_number"><td>{{ r.vat_number }}</td><td>{{ r.customer_name }}</td><td class="num">{{ euro(r.services) }}</td></tr></tbody></table>
        <p class="muted">Doe deze opgaaf zelf bij de Belastingdienst, naast de btw-aangifte. Het totaal hoort gelijk te zijn aan rubriek 3b over dezelfde periode.</p>
      </template>
      <h2>Opbouw per btw-code</h2>
      <table><thead><tr><th>Rubriek</th><th>Btw-code</th><th class="num">Grondslag</th><th class="num">Btw</th></tr></thead>
        <tbody><tr v-for="r in data.rubrics" :key="r.rubric + r.vat_code"><td>{{ r.rubric }}</td><td>{{ vatLabel(r.vat_code) }}</td><td class="num">{{ euro(r.base) }}</td><td class="num">{{ euro(r.vat) }}</td></tr></tbody>
        <tfoot><tr><td colspan="3">Verschuldigd − voorbelasting</td><td class="num">{{ euro(data.netPayable) }}</td></tr></tfoot></table>
      <p>Controle met het grootboek: {{ ok(data.reconciled) }}</p>
      <VatReturns :from="from" :to="to" @changed="refreshVat" />
    </template>
    <template v-else-if="tab === 'grootboek'">
      <table><thead><tr><th>Nr</th><th>Datum</th><th>Omschrijving</th><th>Rekening</th><th>Kostenplaats</th><th class="num">Debet</th><th class="num">Credit</th></tr></thead>
        <tbody><tr v-for="l in data.lines" :key="l.entry_id + l.line_no"><td>{{ l.entry_no }}</td><td>{{ datum(l.posting_date) }}</td><td>{{ l.entry_description }}</td><td>{{ l.code }} {{ l.name }}</td><td>{{ l.cost_centre ?? '' }}</td>
          <td class="num">{{ l.debit !== '0.00' ? euro(l.debit) : '' }}</td><td class="num">{{ l.credit !== '0.00' ? euro(l.credit) : '' }}</td></tr></tbody></table>
    </template>
    <template v-else-if="tab === 'export'">
      <p>Download grootboek (met kostenplaats), proefbalans, openstaande posten van klanten en leveranciers, btw en resultaat per kostenplaats als CSV (UTF-8, puntkomma) met een manifest met controlegetallen.</p>
      <button @click="download">Export voor boekhouder downloaden</button>
      <pre v-if="data.manifest">{{ JSON.stringify(data.manifest.checks, null, 2) }}</pre>
    </template>
  </div>
</template>
