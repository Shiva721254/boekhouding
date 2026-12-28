<script setup lang="ts">
import { euro } from '../api';

interface Line { description: string; unitPrice: string; vatCode: string; revenueAccount: string }
const props = defineProps<{ id: string; products: any[]; line: Line }>();

/** "75.0000" becomes "75,00"; extra decimals stay when they are used. */
const price = (v: string) => { const [i, d = ''] = v.split('.'); return `${i},${d.replace(/0+$/, '').padEnd(2, '0')}`; };
function pick(ev: Event) {
  const el = ev.target as HTMLSelectElement;
  const p = props.products.find((x) => x.id === el.value);
  if (p) Object.assign(props.line, { description: p.name, unitPrice: price(p.unit_price), vatCode: p.vat_code, revenueAccount: p.revenue_account === '8000' ? '' : p.revenue_account ?? '' });
  el.value = ''; // the line has its own copy, which may be changed freely
}
</script>

<template>
  <div v-if="products.length" class="field"><label :for="id">Product of dienst kiezen</label>
    <select :id="id" @change="pick"><option value="">Kies om de regel in te vullen</option><option v-for="p in products" :key="p.id" :value="p.id">{{ p.name }} ({{ euro(p.unit_price) }})</option></select></div>
</template>
