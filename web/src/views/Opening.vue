<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import { api, ApiError, datum, euro, toDecimal } from '../api';

// Start-up from a previous system: open items per customer/supplier against 0990, then the regular opening balance.
const ov = ref<any>({ customers: [], suppliers: [], suspenseBalance: '0.00', complete: true });
const customers = ref<any[]>([]);
const suppliers = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const ci = reactive({ customerId: '', number: '', invoiceDate: '', dueDate: '', amount: '' });
const si = reactive({ supplierId: '', reference: '', billDate: '', dueDate: '', amount: '' });
const ob = reactive({ date: '', lines: [{ accountCode: '', debit: '', credit: '' }] });
const statusClass = (o: any) => (Number(o.outstanding) === 0 ? 'ok' : 'warn');
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() {
  [ov.value, customers.value, suppliers.value] = await Promise.all([api('GET', '/opening-items'), api('GET', '/customers'), api('GET', '/suppliers')]);
}
onMounted(load);

async function addCustomerItem() {
  msg.value = null;
  try {
    const r = await api('POST', '/opening-items/customers', { ...ci, amount: toDecimal(ci.amount) }, { idempotent: true });
    msg.value = { kind: 'ok', text: `Openstaande post ${ci.number} geboekt (beginbalansdatum ${datum(r.openingDate)}).` };
    Object.assign(ci, { number: '', invoiceDate: '', dueDate: '', amount: '' });
    await load();
  } catch (e) { fail(e); }
}
async function addSupplierItem() {
  msg.value = null;
  try {
    const r = await api('POST', '/opening-items/suppliers', { ...si, amount: toDecimal(si.amount) }, { idempotent: true });
    msg.value = { kind: 'ok', text: `Openstaande post ${si.reference} geboekt (beginbalansdatum ${datum(r.openingDate)}).` };
    Object.assign(si, { reference: '', billDate: '', dueDate: '', amount: '' });
    await load();
  } catch (e) { fail(e); }
}
async function postOpeningBalance() {
  msg.value = null;
  try {
    const lines = ob.lines.filter((l) => l.accountCode).map((l) => ({ accountCode: l.accountCode, debit: l.debit ? toDecimal(l.debit) : '0', credit: l.credit ? toDecimal(l.credit) : '0' }));
    await api('POST', '/opening-balance', { date: ob.date, lines }, { idempotent: true });
    msg.value = { kind: 'ok', text: 'Beginbalans geboekt.' };
    ob.lines = [{ accountCode: '', debit: '', credit: '' }];
    await load();
  } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Beginbalans</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div class="card">
    <h2>Stand tussenrekening beginbalans (0990)</h2>
    <p><strong data-testid="suspense-balance">{{ euro(ov.suspenseBalance) }}</strong> ·
      <span :class="['badge', ov.complete ? 'ok' : 'warn']" data-testid="opening-complete">{{ ov.complete ? 'sluit' : 'nog niet sluitend' }}</span></p>
    <p class="hint">Stap 1: boek elke openstaande verkoop- en inkoopfactuur uit het oude pakket hieronder. Stap 2: boek de overige balansposten
      (bank, kas, vermogen) als beginbalans en neem 0990 mee, zodat de tussenrekening op € 0,00 uitkomt. Debiteuren (1300) en crediteuren (1600)
      zitten niet in de beginbalans: die volgen uit de openstaande posten.</p>
  </div>

  <form class="card" @submit.prevent="addCustomerItem">
    <h2>Openstaande verkoopfactuur (debiteur)</h2>
    <div class="row"><div class="field"><label for="oc-cust">Klant</label><select id="oc-cust" v-model="ci.customerId" required><option value="" disabled>Kies</option><option v-for="c in customers" :key="c.id" :value="c.id">{{ c.name }}</option></select></div>
      <div class="field"><label for="oc-num">Factuurnummer oude pakket</label><input id="oc-num" v-model="ci.number" required /></div></div>
    <div class="row"><div class="field"><label for="oc-date">Factuurdatum</label><input id="oc-date" v-model="ci.invoiceDate" type="date" required /></div>
      <div class="field"><label for="oc-due">Vervaldatum</label><input id="oc-due" v-model="ci.dueDate" type="date" required /></div>
      <div class="field"><label for="oc-amt">Openstaand bedrag (incl. btw)</label><input id="oc-amt" v-model="ci.amount" inputmode="decimal" required /></div></div>
    <p class="hint">De btw is al in het oude pakket aangegeven; deze post boekt geen btw.</p>
    <button type="submit">Openstaande post boeken</button>
  </form>

  <form class="card" @submit.prevent="addSupplierItem">
    <h2>Openstaande inkoopfactuur (crediteur)</h2>
    <div class="row"><div class="field"><label for="os-sup">Leverancier</label><select id="os-sup" v-model="si.supplierId" required><option value="" disabled>Kies</option><option v-for="s in suppliers" :key="s.id" :value="s.id">{{ s.name }}</option></select></div>
      <div class="field"><label for="os-ref">Factuurnummer leverancier</label><input id="os-ref" v-model="si.reference" required /></div></div>
    <div class="row"><div class="field"><label for="os-date">Factuurdatum</label><input id="os-date" v-model="si.billDate" type="date" required /></div>
      <div class="field"><label for="os-due">Vervaldatum</label><input id="os-due" v-model="si.dueDate" type="date" required /></div>
      <div class="field"><label for="os-amt">Openstaand bedrag (incl. btw)</label><input id="os-amt" v-model="si.amount" inputmode="decimal" required /></div></div>
    <button type="submit">Openstaande post boeken</button>
  </form>

  <div class="card table-wrap"><h2>Openstaande posten</h2><table>
    <thead><tr><th>Soort</th><th>Relatie</th><th>Nummer</th><th>Datum</th><th>Vervaldatum</th><th class="num">Bedrag</th><th class="num">Nog open</th></tr></thead>
    <tbody>
      <tr v-for="o in ov.customers" :key="o.id"><td>debiteur</td><td>{{ o.party_name }}</td><td>{{ o.number }}</td><td>{{ datum(o.invoice_date) }}</td><td>{{ datum(o.due_date) }}</td>
        <td class="num">{{ euro(o.amount) }}</td><td class="num"><span :class="['badge', statusClass(o)]" :data-testid="`opening-outstanding-${o.number}`">{{ euro(o.outstanding) }}</span></td></tr>
      <tr v-for="o in ov.suppliers" :key="o.id"><td>crediteur</td><td>{{ o.party_name }}</td><td>{{ o.number }}</td><td>{{ datum(o.invoice_date) }}</td><td>{{ datum(o.due_date) }}</td>
        <td class="num">{{ euro(o.amount) }}</td><td class="num"><span :class="['badge', statusClass(o)]" :data-testid="`opening-outstanding-${o.number}`">{{ euro(o.outstanding) }}</span></td></tr>
      <tr v-if="!ov.customers.length && !ov.suppliers.length"><td colspan="7" class="muted">Nog geen openstaande posten.</td></tr>
    </tbody>
  </table></div>

  <form class="card" @submit.prevent="postOpeningBalance">
    <h2>Beginbalans overige balansposten</h2>
    <div class="field"><label for="ob-date">Beginbalansdatum</label><input id="ob-date" v-model="ob.date" type="date" required /><div class="hint">De eerste dag van het eerste boekjaar.</div></div>
    <div v-for="(l, i) in ob.lines" :key="i" class="row">
      <div class="field"><label :for="`ob-acc-${i}`">Rekening regel {{ i + 1 }}</label><input :id="`ob-acc-${i}`" v-model="l.accountCode" placeholder="bijv. 1000" /></div>
      <div class="field"><label :for="`ob-d-${i}`">Debet regel {{ i + 1 }}</label><input :id="`ob-d-${i}`" v-model="l.debit" inputmode="decimal" /></div>
      <div class="field"><label :for="`ob-c-${i}`">Credit regel {{ i + 1 }}</label><input :id="`ob-c-${i}`" v-model="l.credit" inputmode="decimal" /></div>
    </div>
    <div class="row"><button type="button" class="secondary shrink" @click="ob.lines.push({ accountCode: '', debit: '', credit: '' })">Regel toevoegen</button>
      <button type="submit" class="shrink">Beginbalans boeken</button></div>
  </form>
</template>
