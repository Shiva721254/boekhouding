<script setup lang="ts">
import { nextTick, onMounted, reactive, ref } from 'vue';
import { api, ApiError, euro, session, toDecimal } from '../api';
import TurnoverAccount from '../components/TurnoverAccount.vue';
import { loadTreatments, standardVat } from '../vat';

const list = ref<any[]>([]);
const treatments = ref<any[]>([]);
const accounts = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const editing = ref<string | null>(null); // '' is a new one
const deleting = ref<any>(null);
const form = reactive({ name: '', unitPrice: '', vatCode: 'NL_HIGH_21', revenueAccount: '' });
const nameInput = ref<HTMLInputElement | null>(null);
const vatLabel = (code: string) => treatments.value.find((t) => t.code === code)?.label ?? code;
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  [list.value, treatments.value, accounts.value] = await Promise.all([api('GET', '/products'), loadTreatments('forSales'), api('GET', '/accounts')]);
}
onMounted(() => load().catch(fail));

async function edit(p?: any) {
  msg.value = null; deleting.value = null; editing.value = p?.id ?? '';
  Object.assign(form, p ? { name: p.name, unitPrice: p.unit_price.replace(/(\.\d{2}\d*?)0+$/, '$1').replace('.', ','), vatCode: p.vat_code, revenueAccount: p.revenue_account === '8000' ? '' : p.revenue_account ?? '' } : { name: '', unitPrice: '', vatCode: standardVat.value, revenueAccount: '' });
  await nextTick(); nameInput.value?.focus();
}
async function save() {
  try {
    const body = { ...form, unitPrice: toDecimal(form.unitPrice), revenueAccount: form.revenueAccount || undefined };
    const r = editing.value ? await api('PUT', `/products/${editing.value}`, body) : await api('POST', '/products', body);
    msg.value = { kind: 'ok', text: `${r.name} is opgeslagen.` }; editing.value = null; await load();
  } catch (e) { fail(e); }
}
async function remove() {
  try {
    await api('DELETE', `/products/${deleting.value.id}`);
    msg.value = { kind: 'ok', text: `${deleting.value.name} is verwijderd.` }; deleting.value = null; await load();
  } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Producten en diensten</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <form v-if="editing !== null" class="card" data-testid="product-form" @submit.prevent="save">
    <h2>{{ editing ? 'Product of dienst wijzigen' : 'Nieuw product of nieuwe dienst' }}</h2>
    <div class="row"><div class="field"><label for="pr-name">Naam</label><input id="pr-name" ref="nameInput" v-model="form.name" maxlength="500" required /><div class="hint">Komt als omschrijving op de factuur.</div></div>
      <div class="field"><label for="pr-price">Prijs per stuk (excl. btw)</label><input id="pr-price" v-model="form.unitPrice" inputmode="decimal" required /></div>
      <div class="field"><label for="pr-vat">Btw</label><select id="pr-vat" v-model="form.vatCode"><option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}{{ t.enabled ? '' : ' – nog niet beschikbaar' }}</option></select></div>
      <TurnoverAccount id="pr-rev" class="field" :accounts="accounts" :line="form" /></div>
    <div class="row"><button type="submit" class="shrink">Opslaan</button><button type="button" class="secondary shrink" @click="editing = null">Annuleren</button></div>
  </form>
  <div v-if="deleting" class="card" data-testid="product-delete">
    <p><strong>{{ deleting.name }}</strong> verwijderen? Bestaande facturen en offertes veranderen niet.</p>
    <div class="row"><button class="danger shrink" @click="remove">Definitief verwijderen</button><button class="secondary shrink" @click="deleting = null">Annuleren</button></div>
  </div>
  <div class="card table-wrap">
    <p class="hint">Kies een product of dienst op een factuur- of offerteregel om naam, prijs en btw in te vullen. Een nieuwe prijs geldt alleen voor regels die je daarna maakt.</p>
    <button v-if="session.role !== 'viewer'" class="secondary" @click="edit()">Toevoegen</button>
    <table><thead><tr><th>Naam</th><th class="num">Prijs excl. btw</th><th>Btw</th><th></th></tr></thead>
      <tbody><tr v-for="p in list" :key="p.id"><td>{{ p.name }}</td><td class="num">{{ euro(p.unit_price) }}</td><td>{{ vatLabel(p.vat_code) }}</td>
        <td><div v-if="session.role !== 'viewer'" class="row"><button class="secondary shrink" :aria-label="`${p.name} wijzigen`" @click="edit(p)">Wijzigen</button>
          <button class="danger shrink" :aria-label="`${p.name} verwijderen`" @click="editing = null; deleting = p">Verwijderen</button></div></td></tr>
        <tr v-if="!list.length"><td colspan="4" class="muted">Nog geen producten of diensten.</td></tr></tbody></table>
  </div>
</template>
