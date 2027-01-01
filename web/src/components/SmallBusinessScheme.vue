<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import { api, ApiError, datum, euro, session } from '../api';

const kor = ref<any>(null);
const date = ref('');
// The page shows the message, so there is never more than one and they cannot cover each other.
const emit = defineEmits<{ message: [{ kind: string; text: string } | null] }>();
const last = computed(() => kor.value?.periods.at(-1) ?? null);
const running = computed(() => (last.value && !last.value.vat_from ? last.value : null));

const load = async () => { kor.value = await api('GET', '/kor'); };
async function act(work: () => Promise<string>) {
  emit('message', null);
  try { const text = await work(); date.value = ''; await load(); emit('message', { kind: 'ok', text }); }
  catch (e) { emit('message', { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }); }
}
const check = (n: number) => (n > 0 ? ` Let op: vanaf die dag staan er al ${n} facturen of bonnen met de andere btw-regel. Controleer die.` : '');
const start = () => act(async () => { const r = await api('POST', '/kor', { startsOn: date.value }); return `Je doet mee aan de KOR vanaf ${datum(r.startsOn)}.${check(r.otherDocuments)}`; });
const end = () => act(async () => { const r = await api('PUT', `/kor/${last.value.id}`, { vatFrom: date.value }); return `Vanaf ${datum(r.vatFrom)} reken je weer btw.${check(r.otherDocuments)}`; });
const remove = () => act(async () => { await api('DELETE', `/kor/${last.value.id}`); return 'De KOR-periode is verwijderd.'; });
onMounted(() => load().catch(() => { emit('message', { kind: 'error', text: 'De KOR-gegevens konden niet worden geladen.' }); }));
</script>

<template>
  <div class="card" data-testid="kor"><h2>Kleineondernemersregeling (KOR)</h2>
    <p class="hint">Met de KOR reken je geen btw en trek je geen btw af. Het kan alleen bij een omzet van hoogstens € 20.000 per kalenderjaar.
      Aanmelden en afmelden doe je zelf bij de <a href="https://www.belastingdienst.nl/wps/wcm/connect/nl/btw/content/aanmelden-kor" target="_blank" rel="noopener noreferrer">Belastingdienst</a>. Vul hier de datum in die zij bevestigen.</p>
    <template v-if="kor">
      <p v-if="!kor.periods.length">Je doet niet mee.</p>
      <ul v-else><li v-for="p in kor.periods" :key="p.id">Vanaf {{ datum(p.starts_on) }}<template v-if="p.vat_from">, weer btw vanaf {{ datum(p.vat_from) }}</template></li></ul>
      <p>Omzet {{ kor.year }} die meetelt: <strong data-testid="kor-turnover">{{ euro(kor.turnover) }}</strong> van {{ euro(kor.limit) }}.</p>
      <p v-if="running" class="alert info">Heb je eerder btw afgetrokken, bijvoorbeeld op een investering? Dan moet je misschien een deel terugbetalen (herziening). De app berekent dat niet; vraag het na bij de Belastingdienst. Ook met de KOR moet je soms btw aangeven, bijvoorbeeld over een dienst uit het buitenland. Je vindt die btw bij Rapporten, Btw.</p>
      <form v-if="session.role === 'owner'" class="row" @submit.prevent="running ? end() : start()">
        <div class="field"><label for="kor-date">{{ running ? 'Eerste dag waarop je weer btw rekent' : 'Ingangsdatum KOR' }}</label><input id="kor-date" v-model="date" type="date" required /></div>
        <button type="submit" class="shrink">{{ running ? 'KOR beëindigen' : 'KOR instellen' }}</button>
        <button v-if="running" type="button" class="secondary shrink" @click="remove">Per ongeluk ingesteld: verwijderen</button>
      </form>
    </template>
  </div>
</template>
