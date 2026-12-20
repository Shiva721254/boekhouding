<script setup lang="ts">
import { ref } from 'vue';
import { api, ApiError } from '../api';

// Shown after the password step when two-step login is required but not set up yet (D-SEC-1).
// Until it is enabled, the server answers every other request with MFA_SETUP_REQUIRED.
const emit = defineEmits<{ done: []; logout: [] }>();
const setup = ref<{ secret: string; otpauthUri: string } | null>(null);
const code = ref('');
const recoveryCodes = ref<string[]>([]);
const saved = ref(false);
const error = ref('');

async function start() {
  error.value = '';
  try { setup.value = await api('POST', '/api/v1/auth/mfa/setup'); } catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; }
}
async function enable() {
  error.value = '';
  try {
    const r = await api('POST', '/api/v1/auth/mfa/enable', { code: code.value });
    recoveryCodes.value = r.recoveryCodes; setup.value = null; code.value = '';
  } catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; }
}
start();
</script>

<template>
  <div class="card" style="max-width: 620px; margin: 40px auto" data-testid="mfa-enroll">
    <h1>Inloggen in twee stappen instellen</h1>
    <p>Voor deze administratie is inloggen in twee stappen <strong>verplicht voor iedereen</strong>. Na je wachtwoord vraagt de app dan om een code
      uit een authenticator-app op je telefoon (bijvoorbeeld Microsoft Authenticator of Google Authenticator). Zo kan iemand met alleen je wachtwoord niet in je administratie.</p>
    <div v-if="error" class="alert error" role="alert">{{ error }}</div>

    <form v-if="setup" @submit.prevent="enable">
      <ol>
        <li>Kies in je authenticator-app <em>account toevoegen</em> en dan <em>sleutel invoeren</em> (of open de link hieronder op je telefoon).</li>
        <li>Vul deze sleutel in (tijdgebaseerd, 6 cijfers): <code data-testid="mfa-secret">{{ setup.secret }}</code></li>
        <li>Vul de code in die de app nu laat zien.</li>
      </ol>
      <p class="hint"><a :href="setup.otpauthUri">Openen in authenticator-app</a> · Deel deze sleutel met niemand.</p>
      <div class="field"><label for="enroll-code">Code uit de app</label><input id="enroll-code" v-model="code" inputmode="numeric" autocomplete="one-time-code" required /></div>
      <div class="row"><button type="submit" class="shrink">Inschakelen</button>
        <button type="button" class="secondary shrink" @click="emit('logout')">Uitloggen</button></div>
    </form>

    <template v-if="recoveryCodes.length">
      <div class="alert warn" data-testid="recovery-codes">
        <strong>Bewaar deze herstelcodes nu op een veilige plek.</strong> Je ziet ze maar één keer. Met een herstelcode kom je binnen als je telefoon kwijt is; elke code werkt één keer.
        <ul class="codes"><li v-for="c in recoveryCodes" :key="c"><code>{{ c }}</code></li></ul>
      </div>
      <div class="field"><label><input v-model="saved" type="checkbox" /> Ik heb mijn herstelcodes bewaard</label></div>
      <button class="shrink" :disabled="!saved" @click="emit('done')">Doorgaan naar de administratie</button>
    </template>
  </div>
</template>
