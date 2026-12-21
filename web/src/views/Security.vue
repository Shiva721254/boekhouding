<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import { api, ApiError } from '../api';

const status = ref<{ enabled: boolean; recoveryCodesLeft: number; required: boolean } | null>(null);
const setup = ref<{ secret: string; otpauthUri: string } | null>(null);
const recoveryCodes = ref<string[]>([]);
const code = ref('');
const off = reactive({ password: '', code: '', recoveryCode: '' });
const pw = reactive({ current: '', a: '', b: '' });
const msg = ref<{ kind: string; text: string } | null>(null);
const fail = (e: unknown) => { msg.value = { kind: 'error', text: e instanceof ApiError ? e.message : 'Er ging iets mis.' }; };

async function load() { status.value = await api('GET', '/api/v1/auth/mfa'); }
onMounted(load);

async function start() {
  msg.value = null; recoveryCodes.value = [];
  try { setup.value = await api('POST', '/api/v1/auth/mfa/setup'); } catch (e) { fail(e); }
}
async function enable() {
  msg.value = null;
  try {
    const r = await api('POST', '/api/v1/auth/mfa/enable', { code: code.value });
    recoveryCodes.value = r.recoveryCodes; setup.value = null; code.value = '';
    msg.value = { kind: 'ok', text: 'Inloggen in twee stappen staat aan.' };
    await load();
  } catch (e) { fail(e); }
}
async function disable() {
  msg.value = null;
  try {
    const r = await api('POST', '/api/v1/auth/mfa/disable', { password: off.password, code: off.code || undefined, recoveryCode: off.recoveryCode || undefined });
    if (r.mfaSetupRequired) { location.reload(); return; } // back to the required set-up screen
    Object.assign(off, { password: '', code: '', recoveryCode: '' }); recoveryCodes.value = [];
    msg.value = { kind: 'ok', text: 'Inloggen in twee stappen staat uit.' };
    await load();
  } catch (e) { fail(e); }
}
async function changePassword() {
  msg.value = null;
  if (pw.a !== pw.b) { msg.value = { kind: 'error', text: 'De twee nieuwe wachtwoorden zijn niet gelijk.' }; return; }
  try {
    const r = await api('POST', '/api/v1/auth/password/change', { currentPassword: pw.current, newPassword: pw.a });
    Object.assign(pw, { current: '', a: '', b: '' });
    msg.value = { kind: 'ok', text: r.otherSessionsEnded > 0
      ? `Je wachtwoord is gewijzigd. Op ${r.otherSessionsEnded} ander(e) apparaat/apparaten ben je uitgelogd.`
      : 'Je wachtwoord is gewijzigd.' };
  } catch (e) { fail(e); }
}
</script>

<template>
  <h1>Beveiliging</h1>
  <div v-if="msg" :class="['alert', msg.kind]" role="status">{{ msg.text }}</div>
  <div v-if="status" class="card">
    <h2>Inloggen in twee stappen</h2>
    <p><span :class="['badge', status.enabled ? 'ok' : 'warn']" data-testid="mfa-status">{{ status.enabled ? 'aan' : 'uit' }}</span>
      <template v-if="status.enabled"> · nog {{ status.recoveryCodesLeft }} herstelcode(s) over</template></p>
    <p class="hint">Na je wachtwoord vraagt de app om een code uit een authenticator-app op je telefoon (bijvoorbeeld Microsoft Authenticator of Google Authenticator).
      Zo kan iemand met alleen je wachtwoord niet in je administratie.</p>

    <template v-if="!status.enabled">
      <button v-if="!setup" class="shrink" @click="start">Instellen</button>
      <form v-else @submit.prevent="enable">
        <ol>
          <li>Kies in je authenticator-app <em>account toevoegen</em> en dan <em>sleutel invoeren</em> (of open de link hieronder op je telefoon).</li>
          <li>Vul deze sleutel in (tijdgebaseerd, 6 cijfers): <code data-testid="mfa-secret">{{ setup.secret }}</code></li>
          <li>Vul de code in die de app nu laat zien.</li>
        </ol>
        <p class="hint"><a :href="setup.otpauthUri">Openen in authenticator-app</a> · Deel deze sleutel met niemand.</p>
        <div class="field"><label for="mfa-code">Code uit de app</label><input id="mfa-code" v-model="code" inputmode="numeric" autocomplete="one-time-code" required /></div>
        <button type="submit" class="shrink">Inschakelen</button>
      </form>
    </template>

    <div v-if="recoveryCodes.length" class="alert warn" data-testid="recovery-codes">
      <strong>Bewaar deze herstelcodes nu op een veilige plek.</strong> Je ziet ze maar één keer. Met een herstelcode kom je binnen als je telefoon kwijt is; elke code werkt één keer.
      <ul class="codes"><li v-for="c in recoveryCodes" :key="c"><code>{{ c }}</code></li></ul>
    </div>

    <p v-if="status.enabled && status.required" class="hint" data-testid="mfa-required">Inloggen in twee stappen is verplicht voor iedereen en kan niet uit.
      Nieuwe telefoon? Stel de app hieronder opnieuw in; daarna kun je pas verder als de nieuwe app is gekoppeld.</p>
    <form v-if="status.enabled" class="card" @submit.prevent="disable">
      <h3>{{ status.required ? 'Opnieuw instellen (nieuwe telefoon)' : 'Uitschakelen' }}</h3>
      <div class="field"><label for="off-pw">Wachtwoord</label><input id="off-pw" v-model="off.password" type="password" autocomplete="current-password" required /></div>
      <div class="row"><div class="field"><label for="off-code">Code uit de app</label><input id="off-code" v-model="off.code" inputmode="numeric" /></div>
        <div class="field"><label for="off-rc">Of een herstelcode</label><input id="off-rc" v-model="off.recoveryCode" autocomplete="off" /></div></div>
      <button type="submit" class="danger shrink">{{ status.required ? 'Oude app ontkoppelen' : 'Uitschakelen' }}</button>
    </form>
  </div>
  <form class="card" data-testid="change-password" @submit.prevent="changePassword">
    <h2>Wachtwoord wijzigen</h2>
    <p class="hint">Na het wijzigen ben je op je andere apparaten uitgelogd. Hier blijf je ingelogd.</p>
    <div class="field"><label for="cp-cur">Huidig wachtwoord</label><input id="cp-cur" v-model="pw.current" type="password" autocomplete="current-password" required /></div>
    <div class="field"><label for="cp-a">Nieuw wachtwoord</label><input id="cp-a" v-model="pw.a" type="password" autocomplete="new-password" required minlength="10" /><div class="hint">Minimaal 10 tekens.</div></div>
    <div class="field"><label for="cp-b">Nieuw wachtwoord (nog een keer)</label><input id="cp-b" v-model="pw.b" type="password" autocomplete="new-password" required minlength="10" /></div>
    <button type="submit" class="shrink">Wachtwoord wijzigen</button>
  </form>
</template>
