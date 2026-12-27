<script setup lang="ts">
import { computed } from 'vue';

const props = defineProps<{ lines: { vatCode: string }[]; treatments: any[] }>();
const used = computed(() => props.treatments.filter((t) => t.note && t.code !== 'KOR' && props.lines.some((l) => l.vatCode === t.code)));
const eu = computed(() => used.value.some((t) => t.code === 'EU_B2B_SERVICES'));
</script>

<template>
  <div v-if="used.length" class="alert info" data-testid="reverse-charge-hint">
    Je rekent geen btw; de klant geeft die zelf aan. Controleer of de regeling echt geldt voor deze dienst of levering. De klant heeft bij Relaties een btw-id en de juiste landcode nodig. Op de factuur komt “btw verlegd”.
    <template v-if="eu"> Controleer het btw-id eerst op de <a href="https://ec.europa.eu/taxation_customs/vies/" target="_blank" rel="noopener noreferrer">VIES-site van de EU</a>. Diensten rond een gebouw, evenementen, personenvervoer, korte verhuur van een vervoermiddel en horeca volgen andere regels. Doe na afloop ook een opgaaf ICP; de lijst staat bij Rapporten, Btw.</template>
  </div>
</template>
