<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, euro, today } from '../api';

const d = ref<any>(null);
onMounted(async () => {
  const [invoices, items, accounts] = await Promise.all([api('GET', '/sales-invoices'), api('GET', '/bank-items'), api('GET', '/bank-accounts')]);
  const year = today().slice(0, 4);
  const ar = await api('GET', `/reports/receivables-ageing?asOf=${today()}`);
  const rec = accounts[0] ? await api('GET', `/bank-accounts/${accounts[0].id}/reconciliation`) : null;
  const q = Math.floor((Number(today().slice(5, 7)) - 1) / 3);
  const qFrom = `${year}-${String(q * 3 + 1).padStart(2, '0')}-01`;
  const qTo = new Date(Date.UTC(Number(year), q * 3 + 3, 0)).toISOString().slice(0, 10);
  const vat = await api('GET', `/reports/vat?from=${qFrom}&to=${qTo}`);
  d.value = {
    outstanding: ar.total, overdue: invoices.filter((i: any) => i.display_status === 'vervallen'),
    unmatched: items.filter((i: any) => i.match_state === 'unmatched' || i.match_state === 'partially_matched').length,
    review: items.filter((i: any) => i.review_status === 'possible_duplicate').length,
    drafts: invoices.filter((i: any) => i.status === 'draft').length, rec, vat, qLabel: `Q${q + 1} ${year}`,
  };
});
</script>

<template>
  <h1>Overzicht</h1>
  <p class="muted">Alle bedragen komen uit geboekte gegevens. Er zijn geen prognoses op deze pagina.</p>
  <div v-if="d" class="grid">
    <div class="card kpi"><div class="label">Openstaande debiteuren</div><div class="value" data-testid="kpi-outstanding">{{ euro(d.outstanding) }}</div></div>
    <div class="card kpi"><div class="label">Te koppelen banktransacties</div><div class="value">{{ d.unmatched }}</div><a href="#bank">Naar bank</a></div>
    <div class="card kpi"><div class="label">Mogelijk dubbele regels</div><div class="value">{{ d.review }}</div></div>
    <div class="card kpi"><div class="label">Btw-saldo {{ d.qLabel }} (concept)</div><div class="value">{{ euro(d.vat.netPayable) }}</div><a href="#rapporten">Btw-overzicht</a></div>
  </div>
  <div v-if="d" class="card">
    <h2>Aandacht nodig</h2>
    <ul>
      <li v-for="i in d.overdue" :key="i.id">Factuur {{ i.number }} aan {{ i.customer_name }} is vervallen: {{ euro(i.outstanding) }} open.</li>
      <li v-if="d.drafts">{{ d.drafts }} conceptfactu(u)r(en) nog niet uitgereikt.</li>
      <li v-if="d.rec && d.rec.unresolvedClearing !== '0.00' && d.rec.unresolvedClearing !== '0'">Kruisposten bank: {{ euro(d.rec.unresolvedClearing) }} nog niet verwerkt.</li>
      <li v-if="!d.overdue.length && !d.drafts" class="muted">Geen achterstallige facturen.</li>
    </ul>
  </div>
</template>
