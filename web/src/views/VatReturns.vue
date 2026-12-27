<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, ApiError, datum, session, today } from '../api';
import VatCorrections from './VatCorrections.vue';

const props = defineProps<{ from: string; to: string }>();
const emit = defineEmits<{ changed: [] }>();
const preview = ref<any>(null);
const problem = ref('');
const returns = ref<any[]>([]);
const filedOn = ref(today());
const undoing = ref<any>(null);
const reason = ref('');
const msg = ref<{ kind: string; text: string } | null>(null);
const text = (e: unknown) => (e instanceof ApiError ? e.message : 'Er ging iets mis.');
const amount = (payable: string) => (payable.startsWith('-') ? `€ ${payable.slice(1)} terug te krijgen` : `€ ${payable} te betalen`);

async function load() {
  returns.value = await api('GET', '/vat-returns');
  preview.value = null; problem.value = '';
  try { preview.value = await api('GET', `/vat-returns/preview?from=${props.from}&to=${props.to}`); } catch (e) { problem.value = text(e); }
}
async function run(work: () => Promise<string>) {
  try { msg.value = { kind: 'ok', text: await work() }; await load(); } catch (e) { msg.value = { kind: 'error', text: text(e) }; }
}
const file = () => run(async () => {
  const r = await api('POST', '/vat-returns', { from: props.from, to: props.to, filedOn: filedOn.value }, { idempotent: true });
  return `De aangifte is als ingediend gemarkeerd: ${amount(r.payable)}. Boek de betaling straks via Bank op 1830 Btw-afdracht.`;
});
const undo = () => run(async () => {
  await api('POST', `/vat-returns/${undoing.value.id}/undo`, { reason: reason.value }, { idempotent: true });
  undoing.value = null; reason.value = '';
  return 'De markering is ongedaan gemaakt en de boeking is teruggedraaid.';
});
onMounted(load);
</script>

<template>
  <section data-testid="vat-filing">
    <h2>Aangifte ingediend?</h2>
    <p class="hint">Dien de aangifte eerst zelf in bij de Belastingdienst en markeer hem daarna hier. De btw van deze periode gaat dan van 1810 en 1820 naar 1830 Btw-afdracht, en er kan in deze periode geen btw meer bij komen.</p>
    <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
    <p v-if="problem" class="muted">{{ problem }}</p>
    <template v-if="preview">
      <div v-for="b in preview.blockers" :key="b.code" class="alert info">{{ b.message }}</div>
      <div v-for="w in preview.warnings" :key="w.code" class="alert warn">{{ w.message }}</div>
      <form v-if="preview.canFile && session.role !== 'viewer'" class="row" @submit.prevent="file">
        <div class="field"><label for="filed-on">Ingediend op</label><input id="filed-on" v-model="filedOn" type="date" required /></div>
        <button type="submit" class="shrink">Als ingediend markeren</button>
      </form>
    </template>
    <template v-if="returns.length">
      <h3>Ingediende aangiften</h3>
      <table><thead><tr><th>Periode</th><th>Ingediend op</th><th>Bedrag</th><th>Status</th><th></th></tr></thead>
        <tbody><tr v-for="r in returns" :key="r.id"><td>{{ datum(r.start_date) }} t/m {{ datum(r.end_date) }}</td><td>{{ datum(r.filed_on) }}</td><td>{{ amount(r.payable) }}</td>
          <td>{{ r.undone_at ? `ongedaan gemaakt: ${r.undo_reason}` : 'ingediend' }}</td>
          <td><button v-if="!r.undone_at && session.role === 'owner'" type="button" class="secondary" @click="undoing = r; reason = ''">Ongedaan maken</button></td></tr></tbody></table>
      <form v-if="undoing" class="card" @submit.prevent="undo">
        <p class="hint">Alleen als je de aangifte van {{ datum(undoing.start_date) }} t/m {{ datum(undoing.end_date) }} per ongeluk hebt gemarkeerd. Is hij echt ingediend, laat de markering dan staan.</p>
        <div class="field"><label for="undo-reason">Reden</label><input id="undo-reason" v-model="reason" required minlength="5" maxlength="500" /></div>
        <div class="row"><button type="submit" class="danger shrink">Markering ongedaan maken</button><button type="button" class="secondary shrink" @click="undoing = null">Annuleren</button></div>
      </form>
    </template>
    <VatCorrections @changed="load(); emit('changed')" />
  </section>
</template>
