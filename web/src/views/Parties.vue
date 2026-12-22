<script setup lang="ts">
import { nextTick, onMounted, reactive, ref } from 'vue';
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

async function edit(kind: Kind, title: string, p?: any) {
  msg.value = null;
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
        <td><button v-if="session.role !== 'viewer' && !p.erased_at" class="secondary" :aria-label="`${p.name} wijzigen`" @click="edit(s.kind, `${s.one} wijzigen`, p)">Wijzigen</button></td></tr>
        <tr v-if="!lists[s.kind].length"><td colspan="5" class="muted">Nog geen {{ s.title.toLowerCase() }}.</td></tr></tbody></table>
  </div>
</template>
