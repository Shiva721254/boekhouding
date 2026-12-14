<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import { api, ApiError, datum, euro, toDecimal, today } from '../api';

const suppliers = ref<any[]>([]);
const bills = ref<any[]>([]);
const accounts = ref<any[]>([]);
const treatments = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const newSupplier = ref('');
const f = reactive({ supplierId: '', supplierReference: '', billDate: today(), dueDate: today(), description: '', expenseAccountCode: '4500', vatCode: 'NL_HIGH_21', net: '', vat: '', documentId: '', costCentre: '' });
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  [suppliers.value, bills.value, accounts.value, costCentres.value] = await Promise.all([api('GET', '/suppliers'), api('GET', '/purchase-bills'), api('GET', '/accounts'), api('GET', '/cost-centres')]);
  treatments.value = (await api('GET', '/api/v1/meta')).vatTreatments;
}
onMounted(load);

async function addSupplier() {
  try { const s = await api('POST', '/suppliers', { name: newSupplier.value }); newSupplier.value = ''; await load(); f.supplierId = s.id; } catch (e) { fail(e); }
}
async function upload(ev: Event) {
  const file = (ev.target as HTMLInputElement).files?.[0];
  if (!file) return;
  const buf = new Uint8Array(await file.arrayBuffer());
  let bin = ''; for (const b of buf) bin += String.fromCharCode(b);
  try { const d = await api('POST', '/documents', { fileName: file.name, contentBase64: btoa(bin) }); f.documentId = d.id; msg.value = { kind: 'ok', text: 'Bon opgeslagen.' }; }
  catch (e) { fail(e); }
}
async function save() {
  msg.value = null;
  try {
    const body: any = { ...f, net: toDecimal(f.net) };
    if (f.vat) body.vat = toDecimal(f.vat); else delete body.vat;
    if (!f.documentId) delete body.documentId;
    if (!f.costCentre) delete body.costCentre;
    await api('POST', '/purchase-bills', body, { idempotent: true });
    msg.value = { kind: 'ok', text: 'Inkoopfactuur geboekt.' };
    Object.assign(f, { supplierReference: '', description: '', net: '', vat: '', documentId: '' });
    await load();
  } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Inkoop en bonnen</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <form class="card" @submit.prevent="save">
    <h2>Inkoopfactuur of bon boeken</h2>
    <p class="hint">Alleen volledig aftrekbare btw. Gemengd gebruik volgt na goedkeuring door een boekhouder.</p>
    <div class="row"><div class="field"><label for="sup">Leverancier</label><select id="sup" v-model="f.supplierId" required><option value="" disabled>Kies</option><option v-for="s in suppliers" :key="s.id" :value="s.id">{{ s.name }}</option></select></div>
      <div class="field"><label for="newsup">Of nieuwe leverancier</label><input id="newsup" v-model="newSupplier" /></div><button type="button" class="secondary shrink" @click="addSupplier">Toevoegen</button></div>
    <div class="row"><div class="field"><label for="ref">Factuurnummer leverancier</label><input id="ref" v-model="f.supplierReference" required /></div>
      <div class="field"><label for="bd">Factuurdatum</label><input id="bd" v-model="f.billDate" type="date" required /></div>
      <div class="field"><label for="dd">Vervaldatum</label><input id="dd" v-model="f.dueDate" type="date" required /></div></div>
    <div class="field"><label for="desc">Omschrijving</label><input id="desc" v-model="f.description" required /></div>
    <div class="row"><div class="field"><label for="acc">Kostenrekening</label><select id="acc" v-model="f.expenseAccountCode"><option v-for="a in accounts.filter((x) => x.type === 'expense')" :key="a.code" :value="a.code">{{ a.code }} {{ a.name }}</option></select></div>
      <div class="field"><label for="cc">Kostenplaats</label><select id="cc" v-model="f.costCentre"><option value="">Standaard</option><option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.code" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
      <div class="field"><label for="vc">Btw</label><select id="vc" v-model="f.vatCode"><option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}</option></select></div></div>
    <div class="row"><div class="field"><label for="net">Bedrag excl. btw</label><input id="net" v-model="f.net" inputmode="decimal" required /></div>
      <div class="field"><label for="vat">Btw volgens bon (optioneel)</label><input id="vat" v-model="f.vat" inputmode="decimal" /><div class="hint">Leeg laten om te berekenen.</div></div></div>
    <div class="field"><label for="file">Bon of factuur (PDF, PNG of JPEG, max. 10 MB)</label><input id="file" type="file" accept="application/pdf,image/png,image/jpeg" capture="environment" @change="upload" /></div>
    <button type="submit">Boeken</button>
  </form>
  <div class="card table-wrap"><table>
    <thead><tr><th>Datum</th><th>Leverancier</th><th>Nummer</th><th>Omschrijving</th><th>Kostenplaats</th><th class="num">Excl.</th><th class="num">Btw</th><th class="num">Totaal</th><th>Bon</th></tr></thead>
    <tbody><tr v-for="b in bills" :key="b.id"><td>{{ datum(b.bill_date) }}</td><td>{{ b.supplier_name }}</td><td>{{ b.supplier_reference }}</td><td>{{ b.description }}</td><td>{{ b.cost_centre }}</td>
      <td class="num">{{ euro(b.net) }}</td><td class="num">{{ euro(b.vat) }}</td><td class="num">{{ euro(b.gross) }}</td><td>{{ b.document_id ? 'ja' : '' }}</td></tr>
      <tr v-if="!bills.length"><td colspan="9" class="muted">Nog geen inkoopfacturen.</td></tr></tbody>
  </table></div>
</template>
