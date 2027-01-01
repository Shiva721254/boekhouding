<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import { api, ApiError, datum, session } from '../api';

const data = ref<any>(null);
const date = ref('');
// The page shows the message, so there is never more than one and they cannot cover each other.
const emit = defineEmits<{ message: [{ kind: string; text: string } | null] }>();
const last = computed(() => data.value?.periods.at(-1) ?? null);
const running = computed(() => (last.value && !last.value.invoice_from ? last.value : null));

const load = async () => { data.value = await api('GET', '/cash-basis'); };
async function act(work: () => Promise<string>) {
  emit('message', null);
  try { const text = await work(); date.value = ''; await load(); emit('message', { kind: 'ok', text }); }
  catch (e) { emit('message', { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }); }
}
const start = () => act(async () => { const r = await api('POST', '/cash-basis', { startsOn: date.value }); return `Vanaf ${datum(r.startsOn)} geldt het kasstelsel.`; });
const end = () => act(async () => { const r = await api('PUT', `/cash-basis/${last.value.id}`, { invoiceFrom: date.value }); return `Vanaf ${datum(r.invoiceFrom)} geldt het factuurstelsel.`; });
const remove = () => act(async () => { await api('DELETE', `/cash-basis/${last.value.id}`); return 'De periode met het kasstelsel is verwijderd.'; });
onMounted(() => load().catch(() => { emit('message', { kind: 'error', text: 'Het btw-stelsel kon niet worden geladen.' }); }));
</script>

<template>
  <div class="card" data-testid="cash-basis"><h2>Btw-stelsel: factuurstelsel of kasstelsel</h2>
    <p class="hint">Met het factuurstelsel geef je de btw aan in de periode van je factuur. Met het kasstelsel doe je dat pas als de klant betaalt. Btw die je zelf aan leveranciers betaalt, trek je in beide gevallen af in de periode van hun factuur.</p>
    <p class="hint">Je mag het kasstelsel niet zomaar kiezen: het is vooral voor winkels en andere bedrijven die aan particulieren verkopen.
      Kijk eerst bij de <a href="https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_aangifte_doen_en_betalen/bereken_het_bedrag/hoe_berekent_u_het_btw_bedrag/kasstelsel/voor_wie_geldt_het_kasstelsel" target="_blank" rel="noopener noreferrer">Belastingdienst</a> of het voor jou geldt.</p>
    <template v-if="data">
      <p>Nu geldt: <strong data-testid="vat-basis">{{ data.active ? 'kasstelsel' : 'factuurstelsel' }}</strong></p>
      <ul v-if="data.periods.length"><li v-for="p in data.periods" :key="p.id">Kasstelsel vanaf {{ datum(p.starts_on) }}<template v-if="p.invoice_from">, factuurstelsel vanaf {{ datum(p.invoice_from) }}</template></li></ul>
      <form v-if="session.role === 'owner'" class="row" @submit.prevent="running ? end() : start()">
        <div class="field"><label for="cash-date">{{ running ? 'Factuurstelsel vanaf' : 'Kasstelsel vanaf' }}</label><input id="cash-date" v-model="date" type="date" required />
          <div class="hint">De eerste dag van een kwartaal waarin nog geen facturen staan. Elke factuur houdt het stelsel waarmee hij is uitgereikt.</div></div>
        <button type="submit" class="shrink">{{ running ? 'Terug naar het factuurstelsel' : 'Kasstelsel instellen' }}</button>
        <button v-if="running" type="button" class="secondary shrink" @click="remove">Kasstelsel verwijderen</button>
      </form>
    </template>
  </div>
</template>
