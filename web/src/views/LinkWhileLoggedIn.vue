<script setup lang="ts">
import { session } from '../api';

// A reset or invitation link belongs to someone who is logged out. Logging out leaves the link in the address bar,
// so the login screen picks it up.
defineProps<{ kind: 'reset' | 'invite' }>();
const emit = defineEmits<{ logout: []; cancel: [] }>();
</script>

<template>
  <div class="card" style="max-width: 520px; margin: 40px auto" data-testid="link-logged-in">
    <h1>Je bent al ingelogd</h1>
    <p>Je bent ingelogd als <strong>{{ session.displayName }}</strong>.
      <template v-if="kind === 'reset'">Met deze link kies je een nieuw wachtwoord. Log daarvoor eerst uit.</template>
      <template v-else>Met deze uitnodiging maak je een nieuw account. Log daarvoor eerst uit.</template></p>
    <p v-if="kind === 'invite'" class="hint">Is de uitnodiging voor iemand anders? Geef de link dan door en log hier niet uit.</p>
    <div class="row"><button type="button" class="shrink" @click="emit('logout')">Uitloggen en doorgaan</button>
      <button type="button" class="secondary shrink" @click="emit('cancel')">Ingelogd blijven</button></div>
  </div>
</template>
