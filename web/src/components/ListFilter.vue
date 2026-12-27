<script setup lang="ts">
import type { useListFilter } from '../listFilter';

defineProps<{ filter: ReturnType<typeof useListFilter>; hint: string }>();
</script>

<template>
  <div v-if="filter.total" class="row" role="search">
    <div class="field"><label for="lf-text">Zoeken</label><input id="lf-text" v-model="filter.state.text" type="search" :placeholder="hint" /></div>
    <div class="field"><label for="lf-status">Status</label><select id="lf-status" v-model="filter.state.status"><option value="">Alle</option>
      <option v-if="filter.state.status && !filter.statuses.includes(filter.state.status)" :value="filter.state.status">{{ filter.state.status }}</option>
      <option v-for="s in filter.statuses" :key="s" :value="s">{{ s }}</option></select></div>
    <div class="field"><label for="lf-from">Datum vanaf</label><input id="lf-from" v-model="filter.state.from" type="date" /></div>
    <div class="field"><label for="lf-to">Datum tot en met</label><input id="lf-to" v-model="filter.state.to" type="date" /></div>
    <button v-if="filter.active" type="button" class="secondary shrink field" @click="filter.clear()">Filter wissen</button>
  </div>
  <p v-if="filter.active" class="muted" aria-live="polite" data-testid="filter-count">{{ filter.shown.length }} van {{ filter.total }} getoond</p>
</template>
