<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { api, ApiError, datum, euro, session, toDecimal, today } from '../api';
import ListFilter from '../components/ListFilter.vue';
import { useListFilter } from '../listFilter';
import { korActive, loadTreatments, standardVat } from '../vat';

const suppliers = ref<any[]>([]);
const bills = ref<any[]>([]);
const filter = useListFilter('bills', bills, { text: ['supplier_name', 'supplier_reference', 'description'], date: 'bill_date', amount: 'gross' });
const accounts = ref<any[]>([]);
const treatments = ref<any[]>([]);
const costCentres = ref<any[]>([]);
const msg = ref<{ kind: string; text: string } | null>(null);
const newSupplier = ref('');
const f = reactive({ supplierId: '', supplierReference: '', billDate: today(), dueDate: today(), description: '', expenseAccountCode: '4500', vatCode: 'NL_HIGH_21', net: '', vat: '', documentId: '', costCentre: '', supplyDate: '', keepTenYears: false });
const treatment = computed(() => treatments.value.find((t) => t.code === f.vatCode));
const selfAssessed = computed(() => !!treatment.value?.dueRubric);
const asset = reactive({ on: false, years: '5', residual: '', inUseFrom: '' });
// From € 450 on (excl. VAT when it is deductible) something that lasts longer than a year is depreciated.
const looksLikeAsset = computed(() => !asset.on && (Number(toDecimal(f.net)) || 0) + (korActive.value && selfAssessed.value ? ownVat.value : 0) >= 450);
// Since 2026 work of € 30,000 or more (excl. VAT) on a property has its own VAT revision period.
const looksLikeProperty = computed(() => !f.keepTenYears && (Number(toDecimal(f.net)) || 0) >= 30000);
const noDeduction = computed(() => f.vatCode === 'KOR');
const ownVat = computed(() => (Number(toDecimal(f.net)) || 0) * (treatment.value?.rateBp ?? 0) / 10000);
const fileKey = ref(0); // a new key empties the file field, so the next bill does not seem to have this receipt
const open = ref<any>(null);
const reason = ref('');
const statusClass = (st: string) => ({ betaald: 'ok', vervallen: 'bad', 'deels betaald': 'warn', openstaand: 'warn' } as any)[st] ?? '';
async function toggle(b: any) { reason.value = ''; lateReversal.value = false; open.value = open.value?.id === b.id ? null : await api('GET', `/purchase-bills/${b.id}`); }
async function reversePayment(p: any) {
  if (reason.value.trim().length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  try {
    await api('POST', `/bill-payments/${p.id}/reverse`, { reason: reason.value.trim() }, { idempotent: true });
    msg.value = { kind: 'ok', text: 'Betaling teruggedraaid.' }; reason.value = '';
    const id = open.value.id; await load(); open.value = await api('GET', `/purchase-bills/${id}`);
  } catch (e) { fail(e); }
}
async function setYears(b: any, years: number) {
  try {
    await api('POST', `/purchase-bills/${b.id}/retention`, { years });
    msg.value = { kind: 'ok', text: `Inkoopfactuur ${b.supplier_reference}: ${years === 10 ? 'wordt 10 jaar bewaard' : 'volgt de bewaartermijn van de rekening'}.` };
    open.value = await api('GET', `/purchase-bills/${b.id}`);
  } catch (e) { fail(e); }
}
const canReverse = (b: any) => b.kind === 'bill' && !b.reversed_at && b.payments.every((p: any) => p.reversed_at);
async function reverseBill(b: any) {
  if (reason.value.trim().length < 3) { msg.value = { kind: 'error', text: 'Vul eerst een reden in (minstens 3 tekens).' }; return; }
  try {
    await api('POST', `/purchase-bills/${b.id}/reverse`, { reason: reason.value.trim(), date: lateReversal.value ? bookingDate.value : undefined }, { idempotent: true });
    msg.value = { kind: 'ok', text: `Inkoopfactuur ${b.supplier_reference} teruggedraaid. Je kunt hetzelfde nummer nu opnieuw boeken.` }; reason.value = ''; lateReversal.value = false;
    await load(); open.value = await api('GET', `/purchase-bills/${b.id}`);
  } catch (e) { if (filed(e)) lateReversal.value = true; fail(e); }
}
// The VAT return over the bill's date is already filed: ask for a later date, so it is booked as a correction.
const filed = (e: unknown) => e instanceof ApiError && e.code === 'VAT_RETURN_FILED';
const lateBill = ref(false);
const lateReversal = ref(false);
const bookingDate = ref(today());
watch(() => f.billDate, () => { lateBill.value = false; });
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

const expenseAccounts = () => accounts.value.filter((a) => a.type === 'expense' && a.is_active && !a.system_role);
async function load() {
  [suppliers.value, bills.value, accounts.value, costCentres.value] = await Promise.all([api('GET', '/suppliers'), api('GET', '/purchase-bills'), api('GET', '/accounts'), api('GET', '/cost-centres')]);
  if (!expenseAccounts().some((a) => a.code === f.expenseAccountCode)) f.expenseAccountCode = expenseAccounts()[0]?.code ?? '';
  treatments.value = await loadTreatments('forPurchases');
  if (f.vatCode === 'NL_HIGH_21') f.vatCode = standardVat.value;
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
    if (!selfAssessed.value || !f.supplyDate) delete body.supplyDate;
    if (f.vat && !selfAssessed.value && !noDeduction.value) body.vat = toDecimal(f.vat); else delete body.vat;
    if (asset.on) body.asset = { years: Number(asset.years), residual: asset.residual ? toDecimal(asset.residual) : null, inUseFrom: asset.inUseFrom || f.billDate };
    if (!f.keepTenYears) delete body.keepTenYears;
    if (!f.documentId) delete body.documentId;
    if (!f.costCentre) delete body.costCentre;
    if (lateBill.value) body.bookingDate = bookingDate.value;
    await api('POST', '/purchase-bills', body, { idempotent: true });
    msg.value = { kind: 'ok', text: asset.on ? 'Inkoopfactuur geboekt. Je vindt het bedrijfsmiddel bij Bedrijfsmiddelen.' : 'Inkoopfactuur geboekt.' };
    Object.assign(asset, { on: false, years: '5', residual: '', inUseFrom: '' });
    Object.assign(f, { supplierReference: '', description: '', net: '', vat: '', documentId: '', supplyDate: '', keepTenYears: false });
    fileKey.value++; lateBill.value = false;
    filter.clear(); // the new bill must be visible
    await load();
  } catch (e) { if (filed(e)) lateBill.value = true; fail(e); }
}
</script>

<template>
  <h1>Inkoop en bonnen</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <form class="card" @submit.prevent="save">
    <h2>Inkoopfactuur of bon boeken</h2>
    <p class="hint">Alleen volledig aftrekbare btw. Gemengd gebruik volgt na goedkeuring door een boekhouder.</p>
    <div class="row"><div class="field"><label for="sup">Leverancier</label><select id="sup" v-model="f.supplierId" required><option value="" disabled>Kies</option><option v-for="s in suppliers.filter((x) => !x.erased_at)" :key="s.id" :value="s.id">{{ s.name }}</option></select></div>
      <div class="field"><label for="newsup">Of nieuwe leverancier</label><input id="newsup" v-model="newSupplier" /></div><button type="button" class="secondary shrink" @click="addSupplier">Toevoegen</button></div>
    <div class="row"><div class="field"><label for="ref">Factuurnummer leverancier</label><input id="ref" v-model="f.supplierReference" required /></div>
      <div class="field"><label for="bd">Factuurdatum</label><input id="bd" v-model="f.billDate" type="date" required /></div>
      <div class="field"><label for="dd">Vervaldatum</label><input id="dd" v-model="f.dueDate" type="date" required /></div></div>
    <div class="field"><label for="desc">Omschrijving</label><input id="desc" v-model="f.description" required /></div>
    <div class="row"><div v-if="!asset.on" class="field"><label for="acc">Kostenrekening</label><select id="acc" v-model="f.expenseAccountCode"><option v-for="a in expenseAccounts()" :key="a.code" :value="a.code">{{ a.code }} {{ a.name }}</option></select></div>
      <div class="field"><label for="cc">Kostenplaats</label><select id="cc" v-model="f.costCentre"><option value="">Standaard</option><option v-for="k in costCentres.filter((x) => x.is_active)" :key="k.code" :value="k.code">{{ k.code }} {{ k.name }}</option></select></div>
      <div class="field"><label for="vc">Btw</label><select id="vc" v-model="f.vatCode"><option v-for="t in treatments" :key="t.code" :value="t.code" :disabled="!t.enabled">{{ t.label }}</option></select></div></div>
    <div class="row"><div class="field"><label for="net">{{ noDeduction ? 'Bedrag inclusief btw' : 'Bedrag excl. btw' }}</label><input id="net" v-model="f.net" inputmode="decimal" required /></div>
      <div v-if="selfAssessed" class="field"><label for="supply">Datum levering (optioneel)</label><input id="supply" v-model="f.supplyDate" type="date" /><div class="hint">Vul in als die in een andere maand valt dan de factuurdatum. De levering kan bepalen in welke aangifte de btw komt.</div></div>
      <div v-else-if="!noDeduction" class="field"><label for="vat">Btw volgens bon (optioneel)</label><input id="vat" v-model="f.vat" inputmode="decimal" /><div class="hint">Leeg laten om te berekenen.</div></div></div>
    <div class="field"><label class="check"><input v-model="asset.on" type="checkbox" /> Dit is een bedrijfsmiddel waarop ik afschrijf</label>
      <div v-if="looksLikeAsset" class="hint">Kost het € 450 of meer en gebruik je het langer dan een jaar, zoals een laptop? Dan schrijf je erop af. Vink dit dan aan.</div></div>
    <div v-if="asset.on" class="row">
      <div class="field"><label for="as-years">Aantal jaren in gebruik</label><input id="as-years" v-model="asset.years" type="number" min="1" max="50" required /></div>
      <div class="field"><label for="as-residual">Restwaarde (optioneel)</label><input id="as-residual" v-model="asset.residual" inputmode="decimal" /><div class="hint">Wat het na die jaren nog waard is.</div></div>
      <div class="field"><label for="as-from">In gebruik vanaf</label><input id="as-from" v-model="asset.inUseFrom" type="date" /><div class="hint">Leeg: de factuurdatum.</div></div>
    </div>
    <p v-if="asset.on" class="alert info">De aanschafprijs komt op de balans en gaat verdeeld over de jaren naar de kosten, hoogstens 20% per jaar. Gebruik dit niet voor een gebouw, grond of goodwill; daarvoor gelden andere regels.</p>
    <p v-if="selfAssessed" class="alert info">De leverancier rekent geen btw. Je geeft ongeveer {{ euro(ownVat.toFixed(2)) }} btw zelf aan (rubriek {{ treatment.dueRubric }}){{ korActive ? '. Door de KOR trek je die niet af; ze telt mee als kosten.' : ' en trekt hetzelfde bedrag af (5b).' }} Aan de leverancier betaal je alleen het bedrag excl. btw. Voor sommige buitenlandse diensten geldt dit niet, zoals een hotel, een restaurant, personenvervoer of een toegangskaartje. Staat er buitenlandse btw op de factuur, gebruik deze keuze dan niet.</p>
    <p v-if="noDeduction" class="alert info">Je doet mee aan de KOR. De btw op de bon trek je niet af; het hele bedrag is kosten.</p>
    <div class="field"><label class="check"><input v-model="f.keepTenYears" type="checkbox" /> Hoort bij een pand: 10 jaar bewaren</label>
      <div v-if="looksLikeProperty" class="hint">Gaat dit over werk aan een pand, zoals een verbouwing of groot onderhoud? Vink dit dan aan.</div></div>
    <div class="field"><label for="file">Bon of factuur (PDF, PNG of JPEG, max. 10 MB)</label><input id="file" :key="fileKey" type="file" accept="application/pdf,image/png,image/jpeg" capture="environment" @change="upload" /></div>
    <div v-if="lateBill" class="field"><label for="booking-date">Boekdatum van de correctie</label><input id="booking-date" v-model="bookingDate" type="date" required /><div class="hint">De factuurdatum blijft staan. De kosten en de btw komen op deze datum in de boeken, en de btw telt mee als correctie. Je ziet haar terug bij Rapporten, Btw.</div></div>
    <button type="submit">Boeken</button>
  </form>
  <div class="card table-wrap"><ListFilter :filter="filter" hint="Leverancier, nummer, omschrijving of bedrag" /><table>
    <thead><tr><th>Datum</th><th>Leverancier</th><th>Nummer</th><th>Omschrijving</th><th>Kostenplaats</th><th class="num">Totaal</th><th class="num">Open</th><th>Status</th><th>Bon</th><th></th></tr></thead>
    <tbody>
      <template v-for="b in filter.shown" :key="b.id">
        <tr><td>{{ datum(b.bill_date) }}</td><td>{{ b.supplier_name }}</td><td>{{ b.supplier_reference }}</td><td>{{ b.description }}</td><td>{{ b.cost_centre }}</td>
          <td class="num">{{ euro(b.gross) }}</td><td class="num" :data-testid="`bill-outstanding-${b.supplier_reference}`">{{ euro(b.outstanding) }}</td>
          <td><span :class="['badge', statusClass(b.display_status)]" :data-testid="`bill-status-${b.supplier_reference}`">{{ b.display_status }}</span></td>
          <td><a v-if="b.document_id" :href="`/api/v1/workspaces/${session.workspaceId}/documents/${b.document_id}`" :aria-label="`Bon van ${b.supplier_reference} downloaden`">Downloaden</a></td>
          <td><button class="secondary" :aria-expanded="open?.id === b.id" @click="toggle(b)">Betalingen</button></td></tr>
        <tr v-if="open?.id === b.id"><td colspan="10">
          <p v-if="open.reversed_at" class="muted">Deze inkoopfactuur is teruggedraaid: {{ open.reversal_reason }}</p>
          <p v-else-if="!open.payments.length" class="muted">Nog geen betalingen. Koppel een uitgaande banktransactie via Bank.</p>
          <div v-if="canReverse(open) || open.payments.some((p: any) => !p.reversed_at)" class="field"><label for="bp-reason">Reden voor terugdraaien</label><input id="bp-reason" v-model="reason" /></div>
          <table v-if="open.payments.length"><thead><tr><th>Bankdatum</th><th>Omschrijving</th><th class="num">Bedrag</th><th>Status</th><th></th></tr></thead>
              <tbody><tr v-for="p in open.payments" :key="p.id"><td>{{ datum(p.booking_date) }}</td><td>{{ p.bank_description }}</td><td class="num">{{ euro(p.amount) }}</td>
                <td>{{ p.reversed_at ? `teruggedraaid: ${p.reversal_reason}` : 'betaald' }}</td>
                <td><button v-if="!p.reversed_at" class="danger" @click="reversePayment(p)">Terugdraaien</button></td></tr></tbody></table>
          <p v-if="!open.erased_at">{{ open.retention_years === 10 ? 'Deze inkoopfactuur wordt 10 jaar bewaard.' : 'Bewaartermijn: volgens de rekening (meestal 7 jaar).' }}
            <button v-if="session.role === 'owner'" class="secondary" @click="setYears(open, open.retention_years === 10 ? 7 : 10)">{{ open.retention_years === 10 ? 'Termijn van de rekening volgen' : '10 jaar bewaren' }}</button></p>
          <template v-if="canReverse(open)">
            <p class="hint">Verkeerd geboekt? Draai de inkoopfactuur terug en boek die daarna opnieuw. De boeking en de btw worden op dezelfde datum tegengeboekt.</p>
            <div v-if="lateReversal" class="field"><label for="reversal-date">Boekdatum van de correctie</label><input id="reversal-date" v-model="bookingDate" type="date" required /><div class="hint">De btw-aangifte is al ingediend. De tegenboeking komt op deze datum en de btw telt mee als correctie. Je ziet haar terug bij Rapporten, Btw.</div></div>
            <button class="danger" @click="reverseBill(open)">Inkoopfactuur terugdraaien</button>
          </template>
        </td></tr>
      </template>
      <tr v-if="!bills.length"><td colspan="10" class="muted">Nog geen inkoopfacturen.</td></tr>
      <tr v-else-if="!filter.shown.length"><td colspan="10" class="muted">Geen inkoopfacturen gevonden met dit filter.</td></tr></tbody>
  </table></div>
</template>
