<script setup lang="ts">
import { onMounted, onUnmounted, reactive, ref } from 'vue';
import { api, ApiError } from '../api';

const emit = defineEmits<{ done: [] }>();
const mode = ref<'login' | 'signup' | 'invite' | 'forgot' | 'reset'>('login');
const notice = ref('');
const resetToken = ref('');
const newPassword = reactive({ a: '', b: '' });
const openSignup = ref(false);
// An invitation link looks like /#uitnodiging/<token>: the token stays after '#', so it is never sent in a URL to the server.
const invite = ref<{ token: string; kind: string; email: string; role: string; workspaceName: string | null } | null>(null);
const roleNl: Record<string, string> = { bookkeeper: 'boekhouder', viewer: 'meekijker', owner: 'eigenaar' };
const business = () => mode.value === 'signup' || invite.value?.kind === 'owner';

onMounted(async () => {
  try { openSignup.value = (await api('GET', '/api/v1/meta')).openSignup; } catch { /* the login form still works */ }
  await fromLink();
  window.addEventListener('hashchange', onHash);
});
// A link pasted into a tab that already shows the app only changes the part after '#'.
const onHash = () => { error.value = ''; void fromLink(); };
onUnmounted(() => window.removeEventListener('hashchange', onHash));

async function fromLink() {
  if (location.hash.startsWith('#wachtwoord-herstellen/')) {
    resetToken.value = location.hash.slice('#wachtwoord-herstellen/'.length);
    history.replaceState(null, '', location.pathname); // the token is not needed in the address bar any more
    mode.value = 'reset';
    return;
  }
  const token = location.hash.startsWith('#uitnodiging/') ? location.hash.slice('#uitnodiging/'.length) : '';
  if (!token) return;
  mode.value = 'invite';
  try {
    const r = await api('GET', `/api/v1/invitations/${encodeURIComponent(token)}`);
    invite.value = { token, ...r };
    f.email = r.email;
  } catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; }
}
function leaveInvite() { history.replaceState(null, '', location.pathname); error.value = ''; mode.value = 'login'; }
const error = ref('');
const challenge = ref('');
const useRecovery = ref(false);
const second = reactive({ code: '', recoveryCode: '' });
const f = reactive({ email: '', password: '', displayName: '', name: '', legalName: '', addressLine: '', postalCode: '', city: '', kvkNumber: '', vatNumber: '', iban: '' });

async function submit() {
  error.value = '';
  try {
    const biz = { name: f.name, legalName: f.legalName || f.name, addressLine: f.addressLine, postalCode: f.postalCode, city: f.city,
      kvkNumber: f.kvkNumber, vatNumber: f.vatNumber, iban: f.iban, fiscalYear: new Date().getFullYear() };
    if (mode.value === 'signup') {
      await api('POST', '/api/v1/auth/signup', { email: f.email, password: f.password, displayName: f.displayName, business: biz });
    } else if (mode.value === 'invite') {
      if (!invite.value) return;
      await api('POST', '/api/v1/invitations/accept', { token: invite.value.token, password: f.password, displayName: f.displayName,
        business: invite.value.kind === 'owner' ? biz : undefined });
      history.replaceState(null, '', location.pathname);
      mode.value = 'login';
    }
    const r = await api('POST', '/api/v1/auth/login', { email: f.email, password: f.password });
    if (r.mfaRequired) { challenge.value = r.challengeToken; f.password = ''; return; }
    emit('done');
  } catch (e) {
    error.value = e instanceof ApiError ? e.message + (Array.isArray(e.detail) ? ' ' + e.detail.map((d: any) => d.message).join(' ') : '') : 'Er ging iets mis.';
  }
}
async function forgot() {
  error.value = ''; notice.value = '';
  try { notice.value = (await api('POST', '/api/v1/auth/password/forgot', { email: f.email })).message; }
  catch (e) { error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.'; }
}
async function reset() {
  error.value = ''; notice.value = '';
  if (newPassword.a !== newPassword.b) { error.value = 'De twee wachtwoorden zijn niet gelijk.'; return; }
  try {
    await api('POST', '/api/v1/auth/password/reset', { token: resetToken.value, password: newPassword.a });
    mode.value = 'login'; newPassword.a = newPassword.b = '';
    notice.value = 'Je wachtwoord is gewijzigd. Log in met je nieuwe wachtwoord. Op andere apparaten ben je uitgelogd.';
  } catch (e) { error.value = e instanceof ApiError ? e.message + (Array.isArray(e.detail) ? ' ' + e.detail.map((d: any) => d.message).join(' ') : '') : 'Er ging iets mis.'; }
}
async function verify() {
  error.value = '';
  try {
    await api('POST', '/api/v1/auth/mfa/verify', useRecovery.value
      ? { challengeToken: challenge.value, recoveryCode: second.recoveryCode }
      : { challengeToken: challenge.value, code: second.code });
    emit('done');
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Er ging iets mis.';
    if (e instanceof ApiError && (e.status === 429 || e.code === 'MFA_CHALLENGE_EXPIRED')) { challenge.value = ''; second.code = ''; second.recoveryCode = ''; }
  }
}
</script>

<template>
  <div class="card" style="max-width: 520px; margin: 40px auto">
    <h1>{{ challenge ? 'Inloggen: stap 2' : { login: 'Inloggen', invite: 'Uitnodiging accepteren', signup: 'Account aanmaken', forgot: 'Wachtwoord vergeten', reset: 'Nieuw wachtwoord kiezen' }[mode] }}</h1>
    <div v-if="error" class="alert error" role="alert">{{ error }}</div>
    <div v-if="notice" class="alert ok" role="status">{{ notice }}</div>
    <p v-if="mode === 'invite' && invite" data-testid="invite-info">
      <template v-if="invite.kind === 'owner'">Je bent uitgenodigd om je eigen administratie te starten.</template>
      <template v-else>Je bent uitgenodigd als <strong>{{ roleNl[invite.role] }}</strong> voor <strong>{{ invite.workspaceName }}</strong>.</template>
      Kies je naam en een wachtwoord.</p>
    <form v-if="challenge" @submit.prevent="verify">
      <div v-if="!useRecovery" class="field"><label for="otp">Code uit je authenticator-app</label>
        <input id="otp" v-model="second.code" inputmode="numeric" autocomplete="one-time-code" maxlength="7" required /><div class="hint">6 cijfers, ververst elke 30 seconden.</div></div>
      <div v-else class="field"><label for="rc">Herstelcode</label><input id="rc" v-model="second.recoveryCode" autocomplete="off" required /><div class="hint">Elke herstelcode werkt één keer.</div></div>
      <div class="row"><button type="submit" class="shrink">Bevestigen</button>
        <button type="button" class="secondary shrink" @click="useRecovery = !useRecovery">{{ useRecovery ? 'Code uit app gebruiken' : 'Herstelcode gebruiken' }}</button></div>
    </form>
    <form v-else-if="mode === 'forgot'" @submit.prevent="forgot">
      <p>Vul je e-mailadres in. Je krijgt een link om een nieuw wachtwoord te kiezen.</p>
      <div class="field"><label for="fe">E-mailadres</label><input id="fe" v-model="f.email" type="email" autocomplete="username" required /></div>
      <div class="row"><button type="submit" class="shrink">Link versturen</button>
        <button type="button" class="secondary shrink" @click="mode = 'login'; notice = ''">Terug naar inloggen</button></div>
    </form>
    <form v-else-if="mode === 'reset'" @submit.prevent="reset">
      <div class="field"><label for="np1">Nieuw wachtwoord</label><input id="np1" v-model="newPassword.a" type="password" autocomplete="new-password" required minlength="10" /><div class="hint">Minimaal 10 tekens.</div></div>
      <div class="field"><label for="np2">Nieuw wachtwoord (nog een keer)</label><input id="np2" v-model="newPassword.b" type="password" autocomplete="new-password" required minlength="10" /></div>
      <button type="submit" class="shrink">Wachtwoord opslaan</button>
    </form>
    <button v-else-if="mode === 'invite' && !invite && error" type="button" class="secondary shrink" @click="leaveInvite">Terug naar inloggen</button>
    <form v-else-if="mode !== 'invite' || invite" @submit.prevent="submit">
      <div class="field"><label for="email">E-mailadres</label><input id="email" v-model="f.email" type="email" autocomplete="username" required :readonly="mode === 'invite'" /></div>
      <div class="field"><label for="pw">Wachtwoord</label><input id="pw" v-model="f.password" type="password" :autocomplete="mode === 'login' ? 'current-password' : 'new-password'" required minlength="10" />
        <div v-if="mode !== 'login'" class="hint">Minimaal 10 tekens.</div></div>
      <div v-if="mode !== 'login'" class="field"><label for="dn">Je naam</label><input id="dn" v-model="f.displayName" required /></div>
      <template v-if="business()">
        <div class="field"><label for="bn">Bedrijfsnaam</label><input id="bn" v-model="f.name" required /></div>
        <div class="field"><label for="adr">Adres</label><input id="adr" v-model="f.addressLine" autocomplete="street-address" /></div>
        <div class="row">
          <div class="field"><label for="pc">Postcode</label><input id="pc" v-model="f.postalCode" autocomplete="postal-code" /></div>
          <div class="field"><label for="city">Plaats</label><input id="city" v-model="f.city" /></div>
        </div>
        <div class="row">
          <div class="field"><label for="kvk">KVK-nummer</label><input id="kvk" v-model="f.kvkNumber" inputmode="numeric" /><div class="hint">8 cijfers</div></div>
          <div class="field"><label for="btw">Btw-id</label><input id="btw" v-model="f.vatNumber" /><div class="hint">Bijv. NL000099998B57</div></div>
        </div>
        <div class="field"><label for="iban">IBAN zakelijke rekening</label><input id="iban" v-model="f.iban" /></div>
        <p class="hint">Gebruik in deze testversie alleen verzonnen gegevens.</p>
      </template>
      <div class="row"><button type="submit" class="shrink">{{ mode === 'login' ? 'Inloggen' : mode === 'invite' ? 'Account aanmaken en inloggen' : 'Account aanmaken' }}</button>
        <button v-if="openSignup && mode !== 'invite'" type="button" class="secondary shrink" @click="mode = mode === 'login' ? 'signup' : 'login'">{{ mode === 'login' ? 'Nieuw account' : 'Ik heb al een account' }}</button></div>
      <p v-if="mode === 'login'"><button type="button" class="link" @click="mode = 'forgot'; error = ''; notice = ''">Wachtwoord vergeten?</button></p>
      <p v-if="mode === 'login' && !openSignup" class="hint">Nog geen account? Je krijgt toegang via een uitnodiging van de eigenaar van een administratie.</p>
    </form>
  </div>
</template>
