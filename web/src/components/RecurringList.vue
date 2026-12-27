<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, ApiError, datum, euro, session } from '../api';

const list = ref<any[]>([]);
const error = ref('');
const every: Record<number, string> = { 1: 'maand', 3: 'kwartaal', 12: 'jaar' };
const load = async () => { list.value = await api('GET', '/recurring-invoices'); };
const guard = async (work: () => Promise<unknown>) => {
  error.value = '';
  try { await work(); } catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; }
};
const act = (id: string, action: 'pause' | 'resume' | 'stop') => guard(async () => { await api('POST', `/recurring-invoices/${id}/${action}`, {}); await load(); });
onMounted(() => guard(load));
</script>

<template>
  <div v-if="list.length || error" class="card table-wrap" data-testid="recurring-list">
    <h2>Terugkerende facturen</h2>
    <p class="hint">Op elke datum staat er een nieuw concept klaar. Je controleert het en reikt het zelf uit; er wordt niets automatisch verstuurd.</p>
    <div v-if="error" class="alert error" role="alert">{{ error }}</div>
    <table v-if="list.length">
      <thead><tr><th>Klant</th><th>Voorbeeld</th><th>Herhaling</th><th>Volgend concept</th><th>Tot en met</th><th class="num">Totaal</th><th>Status</th><th></th></tr></thead>
      <tbody><tr v-for="r in list" :key="r.id">
        <td>{{ r.customer_name }}</td><td><a :href="`#facturen/${r.source_invoice_id}`">{{ r.number }}</a></td><td>elk{{ r.interval_months === 1 ? "e" : "" }} {{ every[r.interval_months] }}</td>
        <td>{{ r.status === 'active' ? datum(r.next_date) : '' }}</td><td>{{ datum(r.end_date) }}</td><td class="num">{{ euro(r.gross_total) }}</td>
        <td><span :class="['badge', r.last_error ? 'bad' : r.status === 'active' ? 'ok' : 'warn']">{{ r.status === 'active' ? 'actief' : 'gepauzeerd' }}</span>
          <div v-if="r.last_error" class="hint">Concept maken is niet gelukt: {{ r.last_error }}</div></td>
        <td><div v-if="session.role !== 'viewer'" class="row">
          <button v-if="r.status === 'active'" class="secondary shrink" @click="act(r.id, 'pause')">Pauzeren</button>
          <button v-else class="secondary shrink" @click="act(r.id, 'resume')">Hervatten</button>
          <button class="danger shrink" @click="act(r.id, 'stop')">Stoppen</button></div></td></tr></tbody>
    </table>
  </div>
</template>
