<script setup lang="ts">
import { computed } from 'vue';
import { encode } from 'uqr';

// The steps to link an authenticator app. The QR code holds the secret, so it is drawn here in the browser
// and never requested from a server or an outside service.
const props = defineProps<{ secret: string; otpauthUri: string }>();
const QUIET_ZONE = 4; // white modules around the code, required by the QR standard

const qr = computed(() => {
  const { data, size } = encode(props.otpauthUri, { ecc: 'M', border: QUIET_ZONE });
  const path = data.flatMap((row, y) => row.map((dark, x) => (dark ? `M${x} ${y}h1v1h-1z` : ''))).join('');
  return { path, size };
});
</script>

<template>
  <ol>
    <li>Kies in je authenticator-app <em>account toevoegen</em> en scan deze QR-code:
      <svg class="qr" data-testid="mfa-qr" role="img" aria-label="QR-code voor je authenticator-app" :viewBox="`0 0 ${qr.size} ${qr.size}`" shape-rendering="crispEdges">
        <rect width="100%" height="100%" fill="#fff" /><path :d="qr.path" fill="#000" />
      </svg>
      Lukt scannen niet? Kies <em>sleutel invoeren</em> (tijdgebaseerd, 6 cijfers) en vul deze sleutel in: <code data-testid="mfa-secret">{{ secret }}</code></li>
    <li>Vul de code in die de app nu laat zien.</li>
  </ol>
  <p class="hint">Stel je dit op je telefoon in? <a :href="otpauthUri">Openen in authenticator-app</a> · Deel deze QR-code en sleutel met niemand.</p>
</template>
