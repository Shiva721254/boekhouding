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
const emptyAsset = { description: '', boughtOn: '', inUseFrom: '', cost: '', residual: '', years: 5, depreciated: '' };
const oa = reactive({ ...emptyAsset, openingDate: '' });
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
async function addAsset() {
  msg.value = null;
  try {
    const amount = (v: string) => (v ? toDecimal(v) : '0');
    const r = await api('POST', '/assets/opening', { ...oa, cost: toDecimal(oa.cost), residual: amount(oa.residual), depreciated: amount(oa.depreciated) }, { idempotent: true });
    msg.value = { kind: 'ok', text: `${oa.description} overgenomen met een boekwaarde van ${euro(r.bookValue)}. Je vindt het bij Bedrijfsmiddelen.` };
    Object.assign(oa, emptyAsset);
    await load();
  } catch (e) { fail(e); }
}
// CSV import: pick a file, check it (nothing is booked), then book all rows at once.
const imp = reactive({ fileName: '', content: '', createMissingParties: false });
const preview = ref<any>(null);
const importErrors = ref<{ rowNo: number; message: string }[]>([]);
const csvHeader = 'Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag';
const templateHref = 'data:text/csv;charset=utf-8,' + encodeURIComponent('\uFEFF' + [csvHeader,
  'debiteur;Klant B.V.;F-2025-117;15-12-2025;14-01-2026;605,00',
  'crediteur;Leverancier B.V.;INK-9931;20-12-2025;;242,00'].join('\r\n') + '\r\n');

/** Excel "CSV (gescheiden door lijstscheidingsteken)" is often Windows-1252, not UTF-8: try UTF-8 strictly, else fall back. */
async function readText(f: File): Promise<string> {
  const bytes = await f.arrayBuffer();
  try { return new TextDecoder('utf-8', { fatal: true }).decode(bytes); }
  catch { return new TextDecoder('windows-1252').decode(bytes); }
}
async function pickImport(ev: Event) {
  const f = (ev.target as HTMLInputElement).files?.[0];
  preview.value = null; importErrors.value = []; msg.value = null;
  if (!f) return;
  imp.fileName = f.name; imp.content = await readText(f);
  await checkImport();
}
async function checkImport() {
  if (!imp.content) return;
  msg.value = null;
  try {
    preview.value = await api('POST', '/opening-items/import/preview', { content: imp.content, fileName: imp.fileName, createMissingParties: imp.createMissingParties });
    importErrors.value = preview.value.errors;
  } catch (e) { fail(e); }
}
async function commitImport() {
  msg.value = null;
  try {
    const r = await api('POST', '/opening-items/import', { content: imp.content, fileName: imp.fileName, createMissingParties: imp.createMissingParties }, { idempotent: true });
    msg.value = { kind: 'ok', text: `${r.imported} openstaande posten geboekt${r.createdParties ? `, ${r.createdParties} nieuwe relatie(s) aangemaakt` : ''} (beginbalansdatum ${datum(r.openingDate)}).` };
    preview.value = null; importErrors.value = []; Object.assign(imp, { fileName: '', content: '' });
    await load();
  } catch (e) {
    if (e instanceof ApiError && e.code === 'IMPORT_INVALID') importErrors.value = e.detail?.errors ?? [];
    fail(e);
  }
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
    <p class="hint">Stap 1: boek elke openstaande verkoop- en inkoopfactuur uit het oude pakket hieronder, en elk bedrijfsmiddel dat je nog gebruikt. Stap 2: boek de overige balansposten
      (bank, kas, vermogen) als beginbalans en neem 0990 mee, zodat de tussenrekening op € 0,00 uitkomt. Debiteuren (1300) en crediteuren (1600)
      zitten niet in de beginbalans: die volgen uit de openstaande posten. Neem ook 0200 en 0290 niet over voor bedrijfsmiddelen die je hieronder invoert.</p>
  </div>

  <section class="card" aria-labelledby="imp-title">
    <h2 id="imp-title">Openstaande posten importeren (CSV)</h2>
    <p class="hint">Heb je veel openstaande facturen? Exporteer ze uit je oude pakket of Excel als CSV met puntkomma's en de kolommen
      <code>{{ csvHeader }}</code>. Soort is <em>debiteur</em> (verkoopfactuur) of <em>crediteur</em> (inkoopfactuur); datums als dd-mm-jjjj;
      het bedrag is wat nog open staat, inclusief btw. Laat je de vervaldatum leeg, dan rekenen we met de betaaltermijn van de relatie.
      <a :href="templateHref" download="openstaande-posten-voorbeeld.csv">Voorbeeldbestand downloaden</a></p>
    <div class="row">
      <div class="field"><label for="imp-file">Bestand met openstaande posten (CSV)</label><input id="imp-file" type="file" accept=".csv,text/csv" @change="pickImport" /></div>
      <div class="field"><label class="check"><input id="imp-create" v-model="imp.createMissingParties" type="checkbox" @change="checkImport" /> Ontbrekende relaties aanmaken</label>
        <div class="hint">Alleen met de naam en 30 dagen betaaltermijn; vul ze later aan.</div></div>
    </div>
    <div v-if="importErrors.length" class="alert error" data-testid="import-errors">
      <strong>{{ importErrors.length }} fout(en) — er is niets geboekt.</strong>
      <ul><li v-for="(e, i) in importErrors" :key="i">{{ e.rowNo ? `Regel ${e.rowNo}: ` : '' }}{{ e.message }}</li></ul>
    </div>
    <template v-if="preview">
      <p data-testid="import-summary">{{ imp.fileName }}: {{ preview.totals.customers.count }} debiteur(en) {{ euro(preview.totals.customers.amount) }},
        {{ preview.totals.suppliers.count }} crediteur(en) {{ euro(preview.totals.suppliers.amount) }}. Beginbalansdatum {{ datum(preview.openingDate) }}.
        Tussenrekening 0990 gaat van {{ euro(preview.totals.suspenseBefore) }} naar <strong>{{ euro(preview.totals.suspenseAfter) }}</strong>.</p>
      <p v-if="preview.newParties.length" class="hint">Nieuwe relaties: {{ preview.newParties.map((p: any) => `${p.name} (${p.kind})`).join(', ') }}.</p>
      <div class="table-wrap"><table>
        <thead><tr><th>Regel</th><th>Soort</th><th>Relatie</th><th>Nummer</th><th>Datum</th><th>Vervaldatum</th><th class="num">Openstaand</th></tr></thead>
        <tbody><tr v-for="r in preview.rows" :key="r.rowNo"><td>{{ r.rowNo }}</td><td>{{ r.kind }}</td>
          <td>{{ r.partyName }} <span v-if="r.newParty" class="badge warn">nieuw</span></td><td>{{ r.number }}</td><td>{{ datum(r.invoiceDate) }}</td>
          <td>{{ datum(r.dueDate) }}<span v-if="r.dueDateDerived" class="muted"> (termijn)</span></td><td class="num">{{ euro(r.amount) }}</td></tr></tbody>
      </table></div>
      <button type="button" :disabled="!preview.valid" data-testid="import-commit" @click="commitImport">{{ preview.rows.length }} openstaande posten boeken</button>
    </template>
  </section>

  <form class="card" @submit.prevent="addCustomerItem">
    <h2>Openstaande verkoopfactuur (debiteur)</h2>
    <div class="row"><div class="field"><label for="oc-cust">Klant</label><select id="oc-cust" v-model="ci.customerId" required><option value="" disabled>Kies</option><option v-for="c in customers.filter((x) => !x.erased_at)" :key="c.id" :value="c.id">{{ c.name }}</option></select></div>
      <div class="field"><label for="oc-num">Factuurnummer oude pakket</label><input id="oc-num" v-model="ci.number" required /></div></div>
    <div class="row"><div class="field"><label for="oc-date">Factuurdatum</label><input id="oc-date" v-model="ci.invoiceDate" type="date" required /></div>
      <div class="field"><label for="oc-due">Vervaldatum</label><input id="oc-due" v-model="ci.dueDate" type="date" required /></div>
      <div class="field"><label for="oc-amt">Openstaand bedrag (incl. btw)</label><input id="oc-amt" v-model="ci.amount" inputmode="decimal" required /></div></div>
    <p class="hint">De btw is al in het oude pakket aangegeven; deze post boekt geen btw.</p>
    <button type="submit">Openstaande post boeken</button>
  </form>

  <form class="card" @submit.prevent="addSupplierItem">
    <h2>Openstaande inkoopfactuur (crediteur)</h2>
    <div class="row"><div class="field"><label for="os-sup">Leverancier</label><select id="os-sup" v-model="si.supplierId" required><option value="" disabled>Kies</option><option v-for="s in suppliers.filter((x) => !x.erased_at)" :key="s.id" :value="s.id">{{ s.name }}</option></select></div>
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

  <form class="card" data-testid="opening-asset" @submit.prevent="addAsset">
    <h2>Bedrijfsmiddel uit je vorige administratie</h2>
    <p class="hint">Een laptop of machine die je al had en nog gebruikt. De app schrijft het restant af over de maanden die nog over zijn.</p>
    <div class="row"><div class="field"><label for="oa-desc">Omschrijving bedrijfsmiddel</label><input id="oa-desc" v-model="oa.description" maxlength="200" required /></div>
      <div class="field"><label for="oa-open">Datum waarop je begint</label><input id="oa-open" v-model="oa.openingDate" type="date" required /><div class="hint">De beginbalansdatum: de eerste dag van een maand.</div></div></div>
    <div class="row"><div class="field"><label for="oa-bought">Aankoopdatum</label><input id="oa-bought" v-model="oa.boughtOn" type="date" required /></div>
      <div class="field"><label for="oa-use">In gebruik vanaf</label><input id="oa-use" v-model="oa.inUseFrom" type="date" required /></div>
      <div class="field"><label for="oa-years">Aantal jaren in gebruik</label><input id="oa-years" v-model.number="oa.years" type="number" min="1" max="50" required /><div class="hint">Vanaf de ingebruikname, dus ook de jaren die al voorbij zijn.</div></div></div>
    <div class="row"><div class="field"><label for="oa-cost">Aanschafprijs</label><input id="oa-cost" v-model="oa.cost" inputmode="decimal" required /><div class="hint">Zonder de btw die je hebt afgetrokken.</div></div>
      <div class="field"><label for="oa-res">Restwaarde (optioneel)</label><input id="oa-res" v-model="oa.residual" inputmode="decimal" /></div>
      <div class="field"><label for="oa-dep">Al afgeschreven</label><input id="oa-dep" v-model="oa.depreciated" inputmode="decimal" required /><div class="hint">Alles tot de beginbalansdatum. Vul 0 in als er nog niets is afgeschreven.</div></div></div>
    <button type="submit">Bedrijfsmiddel overnemen</button>
  </form>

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
