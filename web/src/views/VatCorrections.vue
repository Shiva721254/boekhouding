<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, ApiError, datum, euro, session, today } from '../api';

const emit = defineEmits<{ changed: [] }>();
const data = ref<any>({ open: [], supplements: [] });
const filedOn = ref(today());
const undoing = ref<any>(null);
const reason = ref('');
const msg = ref<{ kind: string; text: string } | null>(null);
const direction = (amount: string) => (amount.startsWith('-') ? 'terug te krijgen' : 'te betalen');
const amount = (value: string) => `€ ${value.replace('-', '')} ${direction(value)}`;
const exact = (value: string) => `${euro(value.replace('-', ''))} ${direction(value)}`;

async function load() { data.value = await api('GET', '/vat-corrections'); }
async function run(work: () => Promise<string>) {
  try { msg.value = { kind: 'ok', text: await work() }; await load(); emit('changed'); }
  catch (e) { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; }
}
const file = (o: any) => run(async () => {
  const r = await api('POST', `/vat-returns/${o.vatReturnId}/supplements`, { filedOn: filedOn.value }, { idempotent: true });
  return `De suppletie is als ingediend gemarkeerd: ${amount(r.payable)}. Boek de betaling straks via Bank op 1830 Btw-afdracht.`;
});
const undo = () => run(async () => {
  await api('POST', `/vat-supplements/${undoing.value.id}/undo`, { reason: reason.value }, { idempotent: true });
  undoing.value = null; reason.value = '';
  return 'De markering is ongedaan gemaakt en de boeking is teruggedraaid.';
});
onMounted(load);
</script>

<template>
  <section v-if="data.open.length || data.supplements.length" data-testid="vat-corrections">
    <h2>Correcties op ingediende aangiften</h2>
    <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
    <div v-for="o in data.open" :key="o.vatReturnId" class="card">
      <h3>Aangifte {{ datum(o.start_date) }} t/m {{ datum(o.end_date) }}</h3>
      <p>Correctie: {{ exact(o.net) }}</p>
      <p v-if="!o.supplementRequired" class="hint">Samen niet meer dan € 1.000. De correctie telt vanzelf mee in de aangifte over de periode waarin je hem hebt geboekt.</p>
      <template v-else>
        <div class="alert warn">Meer dan € 1.000. Dien binnen 8 weken nadat je de fout ontdekte een suppletie in bij Mijn Belastingdienst Zakelijk (btw, correctie btw-aangifte). Markeer hem daarna hier.</div>
        <p class="hint">De gecorrigeerde cijfers van deze periode. Nieuw totaal: {{ amount(o.correctedPayable) }}. Verschil met wat al is aangegeven: {{ amount(o.supplementPayable) }}.</p>
        <table><thead><tr><th>Rubriek</th><th class="num">Omzet</th><th class="num">Btw</th></tr></thead>
          <tbody><tr v-for="b in o.correctedBoxes" :key="b.rubric"><td>{{ b.rubric }}</td><td class="num">{{ b.baseWholeEuros }}</td><td class="num">{{ b.vatWholeEuros }}</td></tr></tbody></table>
        <form v-if="session.role !== 'viewer'" class="row" @submit.prevent="file(o)">
          <div class="field"><label :for="`supplement-${o.vatReturnId}`">Suppletie ingediend op</label><input :id="`supplement-${o.vatReturnId}`" v-model="filedOn" type="date" required /></div>
          <button type="submit" class="shrink">Suppletie als ingediend markeren</button>
        </form>
      </template>
    </div>
    <template v-if="data.supplements.length">
      <h3>Ingediende suppleties</h3>
      <table><thead><tr><th>Aangifte</th><th>Ingediend op</th><th>Bedrag</th><th>Status</th><th></th></tr></thead>
        <tbody><tr v-for="s in data.supplements" :key="s.id"><td>{{ datum(s.start_date) }} t/m {{ datum(s.end_date) }}</td><td>{{ datum(s.filed_on) }}</td><td>{{ amount(s.payable) }}</td>
          <td>{{ s.undone_at ? `ongedaan gemaakt: ${s.undo_reason}` : 'ingediend' }}</td>
          <td><button v-if="!s.undone_at && session.role === 'owner'" type="button" class="secondary" @click="undoing = s; reason = ''">Ongedaan maken</button></td></tr></tbody></table>
      <form v-if="undoing" class="card" @submit.prevent="undo">
        <p class="hint">Alleen als je de suppletie per ongeluk hebt gemarkeerd. Is hij echt ingediend, laat de markering dan staan.</p>
        <div class="field"><label for="supplement-undo-reason">Reden</label><input id="supplement-undo-reason" v-model="reason" required minlength="5" maxlength="500" /></div>
        <div class="row"><button type="submit" class="danger shrink">Markering ongedaan maken</button><button type="button" class="secondary shrink" @click="undoing = null">Annuleren</button></div>
      </form>
    </template>
  </section>
</template>
