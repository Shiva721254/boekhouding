<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { api, ApiError, datum, euro, session, today } from '../api';

const list = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const open = ref<any>(null);
const form = reactive({ date: today(), reason: '' });
// Years go in order, so the button always offers the oldest one that is missing.
const nextYear = computed(() => { const years = list.value.filter((a) => a.nextYear).map((a) => a.nextYear); return years.length ? Math.min(...years) : null; });
const nextTotal = computed(() => list.value.filter((a) => a.nextYear === nextYear.value).reduce((sum, a) => sum + Number(a.nextAmount), 0).toFixed(2));
const canPost = computed(() => session.role !== 'viewer');

const load = async () => { list.value = await api('GET', '/assets'); };
async function act(work: () => Promise<string>) {
  msg.value = null;
  try { const text = await work(); open.value = null; form.reason = ''; await load(); msg.value = { kind: 'ok', text }; }
  catch (e) { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; }
}
const depreciate = () => act(async () => { const r = await api('POST', '/assets/depreciation', { year: nextYear.value }, { idempotent: true }); return `Afschrijving over ${r.year} geboekt: ${euro(r.total)}.`; });
const dispose = (a: any) => act(async () => { const r = await api('POST', `/assets/${a.billId}/dispose`, { date: form.date }, { idempotent: true }); return `${a.description} is uit de boeken. De boekwaarde van ${euro(r.bookValue)} staat bij de kosten.`; });
const reverse = (a: any) => act(async () => { const r = await api('POST', `/assets/${a.billId}/reverse`, { reason: form.reason }, { idempotent: true }); return r.kind === 'disposal' ? `${a.description} staat weer in de boeken.` : `De afschrijving over ${r.year} van ${a.description} is teruggedraaid.`; });
onMounted(() => load().catch(() => { msg.value = { kind: 'error', text: 'De bedrijfsmiddelen konden niet worden geladen.' }; }));
</script>

<template>
  <h1>Bedrijfsmiddelen</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card">
    <p class="hint">Een bedrijfsmiddel gebruik je langer dan een jaar, zoals een laptop of een machine. De aanschafprijs wordt verdeeld over de jaren waarin je het gebruikt. Toevoegen doe je bij Inkoop, als je de factuur boekt.</p>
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
        <tr><td>{{ a.description }}<div class="hint">{{ a.supplier }}</div></td><td>{{ datum(a.inUseFrom) }}<div v-if="a.disposedOn" class="hint">tot {{ datum(a.disposedOn) }}</div></td>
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
        </td></tr>
      </template>
    </tbody></table></div>
</template>
