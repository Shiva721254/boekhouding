<script setup lang="ts">
import { reactive, ref, watch } from 'vue';
import { api, ApiError, datum, today } from '../api';

const props = defineProps<{ invoiceId: string; invoiceDate: string }>();
const emit = defineEmits<{ done: [text: string]; cancel: [] }>();

/** The first date after today, counted from the invoice itself: this period is already invoiced. */
function nextDate(months: number): string {
  const [y, m, d] = props.invoiceDate.slice(0, 10).split('-').map(Number);
  for (let n = months; ; n += months) {
    const lastDay = new Date(Date.UTC(y, m + n, 0)).getUTCDate();
    const date = new Date(Date.UTC(y, m - 1 + n, Math.min(d, lastDay))).toISOString().slice(0, 10);
    if (date > today()) return date;
  }
}
const f = reactive({ intervalMonths: 1, startDate: nextDate(1), endDate: '' });
watch(() => f.intervalMonths, (months) => { f.startDate = nextDate(months); });
const error = ref('');
const busy = ref(false);

async function save() {
  if (busy.value) return;
  busy.value = true; error.value = '';
  try {
    const r = await api('POST', '/recurring-invoices', { invoiceId: props.invoiceId, intervalMonths: f.intervalMonths, startDate: f.startDate, endDate: f.endDate || null }, { idempotent: true });
    emit('done', r.draftIds.length ? 'Factuur wordt herhaald. Het eerste concept staat al bij Facturen.' : `Factuur wordt herhaald. Het eerste concept komt op ${datum(f.startDate)}.`);
  } catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; } finally { busy.value = false; }
}
</script>

<template>
  <form class="card" style="margin-top: 12px" data-testid="recurring-form" @submit.prevent="save">
    <h3>Factuur herhalen</h3>
    <p class="hint">Op elke datum maakt de app een concept met dezelfde klant en regels. Je controleert het en reikt het zelf uit.</p>
    <div v-if="error" class="alert error" role="alert">{{ error }}</div>
    <div class="row">
      <div class="field"><label for="rec-every">Hoe vaak</label><select id="rec-every" v-model.number="f.intervalMonths"><option :value="1">Elke maand</option><option :value="3">Elk kwartaal</option><option :value="12">Elk jaar</option></select></div>
      <div class="field"><label for="rec-start">Eerste concept op</label><input id="rec-start" v-model="f.startDate" type="date" :min="today()" required /></div>
      <div class="field"><label for="rec-end">Laatste datum (optioneel)</label><input id="rec-end" v-model="f.endDate" type="date" :min="f.startDate" /></div>
    </div>
    <div class="row"><button type="submit" class="shrink" :disabled="busy">Herhaling starten</button><button type="button" class="secondary shrink" @click="emit('cancel')">Annuleren</button></div>
  </form>
</template>
