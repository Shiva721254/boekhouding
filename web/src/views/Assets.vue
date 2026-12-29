<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { api, ApiError, datum, euro, session, today } from '../api';

const list = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const open = ref<any>(null);
const form = reactive({ date: today(), reason: '' });
// Years go in order, so the button always offers the oldest one that is missing.
const nextYear = computed(() => { const years = list.value.filter((a) => a.nextYear).map((a) => a.nextYear); return years.length ? Math.min(...years) : null; });
const nextTotal = computed(() => list.value.filter((a) => a.nextYear === nextYear.value).reduce((sum, a) => sum + Number(a.nextAmount), 0).toFixed(2));
const canPost = computed(() => session.role !== 'viewer');

// KIA: an indication for the income tax return. What is unticked is only kept on this page.
const kiaYear = ref(Number(today().slice(0, 4)));
const kia = ref<any>(null);
const leftOut = ref<string[]>([]);
let lastAsked = 0; // a slow answer to an earlier question must not replace the newest one
const loadKia = async () => {
  const asked = ++lastAsked;
  const answer = await api('GET', `/assets/allowance?year=${kiaYear.value}&exclude=${leftOut.value.join(',')}`);
  if (asked === lastAsked) kia.value = answer;
};
const showKia = () => loadKia().catch(() => { msg.value = { kind: 'error', text: 'De investeringsaftrek kon niet worden berekend.' }; });
watch(kiaYear, () => { leftOut.value = []; if (kiaYear.value >= 2000 && kiaYear.value <= 2100) showKia(); });
const countAsset = (id: string, counts: boolean) => { leftOut.value = counts ? leftOut.value.filter((x) => x !== id) : [...leftOut.value, id]; showKia(); };
const load = async () => { list.value = await api('GET', '/assets'); await loadKia(); };
async function act(work: () => Promise<string>) {
  msg.value = null;
  try { const text = await work(); open.value = null; form.reason = ''; await load(); msg.value = { kind: 'ok', text }; }
  catch (e) { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; }
}
const depreciate = () => act(async () => { const r = await api('POST', '/assets/depreciation', { year: nextYear.value }, { idempotent: true }); return `Afschrijving over ${r.year} geboekt: ${euro(r.total)}.`; });
const dispose = (a: any) => act(async () => { const r = await api('POST', `/assets/${a.billId}/dispose`, { date: form.date }, { idempotent: true }); return `${a.description} is uit de boeken. De boekwaarde van ${euro(r.bookValue)} staat bij de kosten.`; });
const reverse = (a: any) => act(async () => { const r = await api('POST', `/assets/${a.billId}/reverse`, { reason: form.reason }, { idempotent: true }); return r.kind === 'disposal' ? `${a.description} staat weer in de boeken.` : `De afschrijving over ${r.year} van ${a.description} is teruggedraaid.`; });
const reverseOpening = (a: any) => act(async () => { await api('POST', `/assets/${a.billId}/reverse-opening`, { reason: form.reason }, { idempotent: true }); return `${a.description} is teruggedraaid. Voer het zo nodig opnieuw in bij Beginbalans.`; });
onMounted(() => load().catch(() => { msg.value = { kind: 'error', text: 'De bedrijfsmiddelen konden niet worden geladen.' }; }));
</script>

<template>
  <h1>Bedrijfsmiddelen</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card">
    <p class="hint">Een bedrijfsmiddel gebruik je langer dan een jaar, zoals een laptop of een machine. De aanschafprijs wordt verdeeld over de jaren waarin je het gebruikt. Toevoegen doe je bij Inkoop, als je de factuur boekt. Had je het al voordat je met deze app begon, voeg het dan toe bij Beginbalans.</p>
    <p v-if="!nextYear" class="muted">Er is nu niets af te schrijven.</p>
    <template v-else>
      <p>Afschrijving over {{ nextYear }}: <strong data-testid="next-depreciation">{{ euro(nextTotal) }}</strong>, geboekt op 31 december {{ nextYear }}.</p>
      <button v-if="canPost" type="button" @click="depreciate">Afschrijving {{ nextYear }} boeken</button>
    </template>
  </div>
  <div class="card table-wrap"><table>
    <caption class="sr-only">Bedrijfsmiddelen</caption>
    <thead><tr><th>Omschrijving</th><th>In gebruik</th><th class="num">Aanschaf</th><th class="num">Restwaarde</th><th class="num">Jaren</th><th class="num">Afgeschreven</th><th class="num">Boekwaarde</th><th></th></tr></thead>
    <tbody>
      <tr v-if="!list.length"><td colspan="8" class="muted">Nog geen bedrijfsmiddelen.</td></tr>
      <template v-for="a in list" :key="a.billId">
        <tr><td>{{ a.description }}<div class="hint">{{ a.takenOver ? 'Uit je vorige administratie' : a.supplier }}</div></td><td>{{ datum(a.inUseFrom) }}<div v-if="a.disposedOn" class="hint">tot {{ datum(a.disposedOn) }}</div></td>
          <td class="num">{{ euro(a.cost) }}</td><td class="num">{{ euro(a.residual) }}</td><td class="num">{{ a.years }}</td><td class="num">{{ euro(a.depreciated) }}</td><td class="num">{{ euro(a.bookValue) }}</td>
          <td><button v-if="canPost" class="secondary" :aria-expanded="open === a.billId" :aria-label="`${a.description} wijzigen`" @click="open = open === a.billId ? null : a.billId">Wijzigen</button></td></tr>
        <tr v-if="open === a.billId"><td colspan="8">
          <form v-if="!a.disposedOn" @submit.prevent="dispose(a)">
            <p class="hint">Verkocht, kapot of niet meer in gebruik? De boekwaarde gaat dan naar de kosten. Verkoop je het, maak dan ook een gewone factuur voor de verkoopprijs.</p>
            <div class="row"><div class="field"><label for="as-date">Datum</label><input id="as-date" v-model="form.date" type="date" required /></div><button type="submit" class="secondary shrink">Uit de boeken halen</button></div>
          </form>
          <form v-if="a.lastYear" @submit.prevent="reverse(a)">
            <div class="row"><div class="field"><label for="as-reason">Reden voor terugdraaien</label><input id="as-reason" v-model="form.reason" required /></div>
              <button type="submit" class="danger shrink">{{ a.disposedOn ? 'Weer in de boeken zetten' : `Afschrijving ${a.lastYear} terugdraaien` }}</button></div>
          </form>
          <form v-else-if="a.takenOver" @submit.prevent="reverseOpening(a)">
            <p class="hint">Verkeerd overgenomen uit je vorige administratie? Draai het terug en voer het opnieuw in bij Beginbalans.</p>
            <div class="row"><div class="field"><label for="as-reason">Reden voor terugdraaien</label><input id="as-reason" v-model="form.reason" required /></div>
              <button type="submit" class="danger shrink">Overname terugdraaien</button></div>
          </form>
        </td></tr>
      </template>
    </tbody></table></div>
  <div class="card table-wrap" data-testid="kia">
    <h2>Investeringsaftrek (KIA)</h2>
    <p class="hint">Investeer je in een jaar genoeg in bedrijfsmiddelen, dan mag je in je aangifte inkomstenbelasting een extra bedrag van de winst aftrekken. Dit is een indicatie; er wordt niets geboekt. Je neemt het bedrag zelf over in de aangifte.</p>
    <div class="field"><label for="kia-year">Jaar van de investering</label><input id="kia-year" v-model.number="kiaYear" type="number" min="2000" max="2100" /></div>
    <template v-if="kia">
      <p v-if="!kia.assets.length" class="muted">Geen bedrijfsmiddelen gekocht in {{ kia.year }}.</p>
      <table v-else><thead><tr><th>Telt mee</th><th>Bedrijfsmiddel</th><th class="num">Aanschaf</th></tr></thead>
        <tbody><tr v-for="a in kia.assets" :key="a.billId">
          <td><input type="checkbox" :aria-label="`${a.description} telt mee`" :checked="!a.tooSmall && !leftOut.includes(a.billId)" :disabled="a.tooSmall" @change="countAsset(a.billId, ($event.target as HTMLInputElement).checked)" /></td>
          <td>{{ a.description }}<div v-if="a.tooSmall" class="hint">Minder dan € 450: telt niet mee.</div><div v-if="a.usedLater" class="hint">Pas in een later jaar in gebruik: over {{ kia.year }} telt dan hoogstens wat je dat jaar al hebt betaald. Dat rekent de app niet uit.</div></td>
          <td class="num">{{ euro(a.cost) }}</td></tr></tbody></table>
      <p v-if="!kia.known" class="alert info">De app kent de KIA-bedragen van {{ kia.year }} niet. Kijk op belastingdienst.nl.</p>
      <p v-else>Geïnvesteerd in {{ kia.year }}: {{ euro(kia.invested) }}. Investeringsaftrek: <strong data-testid="kia-amount">{{ euro(kia.kia) }}</strong>
        <span class="hint">Je krijgt aftrek bij een totaal van meer dan {{ euro(kia.above) }} en hoogstens {{ euro(kia.upTo) }}.</span></p>
      <p class="hint">Haal het vinkje weg bij wat niet meetelt, zoals een personenauto (behalve voor beroepsvervoer), grond, een woonhuis, iets wat je verhuurt, of iets wat je van familie of vanuit privé hebt overgenomen. Verkoop je een bedrijfsmiddel binnen 5 jaar, dan moet je soms een deel van de aftrek weer bij de winst tellen.</p>
    </template>
  </div>
</template>
