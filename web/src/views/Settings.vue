<script setup lang="ts">
import { onMounted, ref } from 'vue';
import { api, ApiError, datum, session } from '../api';

const periods = ref<any[]>([]);
const audit = ref<any[]>([]);
const members = ref<any[]>([]);
const reason = ref('');
const msg = ref<{ kind: string; text: string } | null>(null);
const statusNl: Record<string, string> = { open: 'open', reviewed: 'gecontroleerd', locked: 'afgesloten' };

async function load() {
  [periods.value, audit.value, members.value] = await Promise.all([api('GET', '/periods'), api('GET', '/audit-events?limit=100'), api('GET', '/members')]);
}
onMounted(load);
async function setStatus(p: any, status: string) {
  try { await api('POST', `/periods/${p.id}/status`, { status, reason: reason.value }); msg.value = { kind: 'ok', text: `Periode ${datum(p.start_date)} is nu ${statusNl[status]}.` }; await load(); }
  catch (e) { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; }
}
</script>

<template>
  <h1>Periodes en logboek</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card table-wrap">
    <h2>Boekperiodes</h2>
    <div class="field"><label for="reason">Reden bij heropenen</label><input id="reason" v-model="reason" /></div>
    <table><thead><tr><th>Periode</th><th>Status</th><th></th></tr></thead>
      <tbody><tr v-for="p in periods" :key="p.id"><td>{{ datum(p.start_date) }} t/m {{ datum(p.end_date) }}</td><td>{{ statusNl[p.status] }}</td>
        <td><button v-if="p.status !== 'locked'" class="secondary" @click="setStatus(p, 'locked')">Afsluiten</button>
          <button v-if="p.status !== 'open' && session.role === 'owner'" class="secondary" @click="setStatus(p, 'open')">Heropenen</button></td></tr></tbody></table>
  </div>
  <div class="card table-wrap"><h2>Toegang</h2>
    <table><tbody><tr v-for="m in members" :key="m.id"><td>{{ m.display_name }}</td><td>{{ m.email }}</td><td>{{ m.role }}</td></tr></tbody></table></div>
  <div class="card table-wrap"><h2>Logboek (laatste 100)</h2>
    <table><thead><tr><th>Tijd</th><th>Wie</th><th>Actie</th><th>Details</th></tr></thead>
      <tbody><tr v-for="a in audit" :key="a.id"><td>{{ new Date(a.created_at).toLocaleString('nl-NL', { timeZone: 'Europe/Amsterdam' }) }}</td><td>{{ a.actor }}</td><td>{{ a.action }}</td><td><code>{{ JSON.stringify(a.data) }}</code></td></tr></tbody></table></div>
</template>
