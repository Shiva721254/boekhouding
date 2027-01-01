<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, reactive, ref } from 'vue';
import { api, ApiError, session } from '../api';

type Kind = 'customers' | 'suppliers';
const lists = reactive<Record<Kind, any[]>>({ customers: [], suppliers: [] });
const sections: { kind: Kind; title: string; one: string; add: string }[] = [
  { kind: 'customers', title: 'Klanten', one: 'Klant', add: 'Nieuwe klant' },
  { kind: 'suppliers', title: 'Leveranciers', one: 'Leverancier', add: 'Nieuwe leverancier' },
];
const msg = ref<{ kind: string; text: string } | null>(null);
const editing = ref<{ kind: Kind; id: string | null; title: string } | null>(null);
const empty = () => ({ name: '', addressLine: '', postalCode: '', city: '', country: 'NL', kvkNumber: '', vatNumber: '', email: '', paymentTermsDays: 30 });
const form = reactive(empty());
const nameInput = ref<HTMLInputElement | null>(null);

async function load() {
  [lists.customers, lists.suppliers] = await Promise.all([api('GET', '/customers'), api('GET', '/suppliers')]);
}
onMounted(load);

// The server removes the details in the background, normally within a minute: look again until that is done.
const erasing = ref<{ kind: Kind; id: string; name: string } | null>(null);
let poll: ReturnType<typeof setTimeout> | undefined;
onUnmounted(() => clearTimeout(poll));
async function waitForErasure(e: { kind: Kind; id: string }, tries = 45) {
  await load();
  const p = lists[e.kind].find((x) => x.id === e.id);
  if (p?.erased_at) msg.value = { kind: 'ok', text: 'De gegevens zijn verwijderd.' };
  else if (!p?.erase_requested_at) msg.value = { kind: 'error', text: 'De gegevens zijn niet verwijderd: deze relatie staat intussen in je boekhouding.' };
  else if (tries > 0) poll = setTimeout(() => waitForErasure(e, tries - 1).catch(() => {}), 2000);
}
function askErase(kind: Kind, p: any) {
  msg.value = null; editing.value = null;
  erasing.value = { kind, id: p.id, name: p.name };
  window.scrollTo({ top: 0 });
}
async function erase() {
  const e = erasing.value!;
  erasing.value = null;
  try {
    await api('POST', `/${e.kind}/${e.id}/erase`);
    msg.value = { kind: 'ok', text: 'De gegevens worden nu verwijderd. Dit duurt meestal minder dan een minuut.' };
    clearTimeout(poll); await waitForErasure(e);
  } catch (x) { msg.value = { kind: 'error', text: x instanceof ApiError ? x.message : 'Er ging iets mis.' }; }
}

async function edit(kind: Kind, title: string, p?: any) {
  msg.value = null; erasing.value = null;
  editing.value = { kind, id: p?.id ?? null, title };
  Object.assign(form, p ? { name: p.name, addressLine: p.address_line, postalCode: p.postal_code, city: p.city, country: p.country, kvkNumber: p.kvk_number, vatNumber: p.vat_number, email: p.email, paymentTermsDays: p.payment_terms_days } : empty());
  await nextTick(); nameInput.value?.focus();
}
async function save() {
  const e = editing.value!;
  try {
    const r = e.id ? await api('PATCH', `/${e.kind}/${e.id}`, form) : await api('POST', `/${e.kind}`, form);
    msg.value = { kind: 'ok', text: `${r.name} is opgeslagen.` }; editing.value = null; await load();
  } catch (x) { msg.value = { kind: 'error', text: x instanceof ApiError ? x.message : 'Er ging iets mis.' }; }
}
</script>

<template>
  <h1>Relaties</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div v-if="erasing" class="card" data-testid="relatie-verwijderen">
    <h2>Gegevens van {{ erasing.name }} verwijderen</h2>
    <p>Gebruik dit als iemand vraagt om zijn of haar gegevens te verwijderen. De naam, het adres, het e-mailadres, het KVK-nummer en het btw-id verdwijnen.<template v-if="erasing.kind === 'customers'"> Ook de concepten en de offertes die niet zijn geaccepteerd worden verwijderd.</template> Dit kan niet ongedaan worden gemaakt.</p>
    <p class="hint">Een relatie met een factuur blijft staan, want die moet je van de wet bewaren. In reservekopieën staan de gegevens nog tot die kopieën verlopen. Bankregels en bijlagen veranderen niet.</p>
    <div class="row"><button class="danger shrink" @click="erase">Definitief verwijderen</button><button class="secondary shrink" @click="erasing = null">Annuleren</button></div>
  </div>
  <form v-if="editing" class="card" data-testid="relatie-formulier" @submit.prevent="save">
    <h2>{{ editing.title }}</h2>
    <p v-if="editing.id && editing.kind === 'customers'" class="hint">Facturen die al zijn uitgereikt veranderen niet. Concepten en nieuwe facturen krijgen de nieuwe gegevens zodra je ze uitreikt.</p>
    <div class="row"><div class="field"><label for="p-name">Naam</label><input id="p-name" ref="nameInput" v-model="form.name" maxlength="200" required /></div>
      <div class="field"><label for="p-email">E-mailadres</label><input id="p-email" v-model="form.email" type="email" maxlength="200" /></div></div>
    <div class="row"><div class="field"><label for="p-adr">Adres</label><input id="p-adr" v-model="form.addressLine" maxlength="200" /></div>
      <div class="field"><label for="p-pc">Postcode</label><input id="p-pc" v-model="form.postalCode" maxlength="20" /></div>
      <div class="field"><label for="p-city">Plaats</label><input id="p-city" v-model="form.city" maxlength="100" /></div>
      <div class="field"><label for="p-country">Landcode</label><input id="p-country" v-model="form.country" maxlength="2" /></div></div>
    <div class="row"><div class="field"><label for="p-kvk">KVK-nummer</label><input id="p-kvk" v-model="form.kvkNumber" maxlength="20" /></div>
      <div class="field"><label for="p-vat">Btw-id</label><input id="p-vat" v-model="form.vatNumber" maxlength="20" /></div>
      <div class="field"><label for="p-terms">Betaaltermijn (dagen)</label><input id="p-terms" v-model.number="form.paymentTermsDays" type="number" min="0" max="365" required /></div></div>
    <div class="row"><button type="submit" class="shrink">Opslaan</button><button type="button" class="secondary shrink" @click="editing = null">Annuleren</button></div>
  </form>
  <div v-for="s in sections" :key="s.kind" class="card table-wrap" :data-testid="s.kind">
    <h2>{{ s.title }}</h2>
    <button v-if="session.role !== 'viewer'" class="secondary" @click="edit(s.kind, s.add)">{{ s.add }}</button>
    <table><thead><tr><th>Naam</th><th>Adres</th><th>E-mailadres</th><th>Betaaltermijn</th><th></th></tr></thead>
      <tbody><tr v-for="p in lists[s.kind]" :key="p.id"><td>{{ p.name }}</td><td>{{ [p.address_line, `${p.postal_code} ${p.city}`.trim()].filter(Boolean).join(', ') }}</td><td>{{ p.email }}</td><td>{{ p.payment_terms_days }} dagen</td>
        <td><span v-if="p.erase_requested_at && !p.erased_at" class="muted">Wordt verwijderd</span>
          <div v-else-if="session.role !== 'viewer' && !p.erased_at" class="actions"><button class="secondary" :aria-label="`${p.name} wijzigen`" @click="edit(s.kind, `${s.one} wijzigen`, p)">Wijzigen</button>
            <button v-if="session.role === 'owner'" class="secondary" :aria-label="`Gegevens van ${p.name} verwijderen`" @click="askErase(s.kind, p)">Gegevens verwijderen</button></div></td></tr>
        <tr v-if="!lists[s.kind].length"><td colspan="5" class="muted">Nog geen {{ s.title.toLowerCase() }}.</td></tr></tbody></table>
  </div>
</template>
