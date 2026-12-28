<script setup lang="ts">
import { computed } from 'vue';

/** The turnover account of a line. Shown once the workspace has an own one (8xxx); until then everything goes to 8000. */
const props = defineProps<{ id: string; accounts: any[]; line: { revenueAccount: string } }>();
const own = computed(() => props.accounts.filter((a) => a.type === 'revenue' && a.code.startsWith('8') && a.is_active && !a.system_role));
</script>

<template>
  <div v-if="own.length"><label :for="id">Omzetrekening</label><select :id="id" v-model="line.revenueAccount"><option value="">8000 Omzet dienstverlening</option>
    <option v-for="a in own" :key="a.code" :value="a.code">{{ a.code }} {{ a.name }}</option></select></div>
</template>
