<script setup lang="ts">
import { reactive, ref } from 'vue';
import { api, ApiError } from '../api';

const emit = defineEmits<{ done: [] }>();
const mode = ref<'login' | 'signup'>('login');
const error = ref('');
const f = reactive({ email: '', password: '', displayName: '', name: '', legalName: '', addressLine: '', postalCode: '', city: '', kvkNumber: '', vatNumber: '', iban: '' });

async function submit() {
  error.value = '';
  try {
    if (mode.value === 'signup') {
      await api('POST', '/api/v1/auth/signup', {
        email: f.email, password: f.password, displayName: f.displayName,
        business: { name: f.name, legalName: f.legalName || f.name, addressLine: f.addressLine, postalCode: f.postalCode, city: f.city,
          kvkNumber: f.kvkNumber, vatNumber: f.vatNumber, iban: f.iban, fiscalYear: new Date().getFullYear() },
      });
    }
    await api('POST', '/api/v1/auth/login', { email: f.email, password: f.password });
    emit('done');
  } catch (e) {
    error.value = e instanceof ApiError ? e.message + (Array.isArray(e.detail) ? ' ' + e.detail.map((d: any) => d.message).join(' ') : '') : 'Er ging iets mis.';
  }
}
</script>

<template>
  <div class="card" style="max-width: 520px; margin: 40px auto">
    <h1>{{ mode === 'login' ? 'Inloggen' : 'Account aanmaken' }}</h1>
    <div v-if="error" class="alert error" role="alert">{{ error }}</div>
    <form @submit.prevent="submit">
      <div class="field"><label for="email">E-mailadres</label><input id="email" v-model="f.email" type="email" autocomplete="username" required /></div>
      <div class="field"><label for="pw">Wachtwoord</label><input id="pw" v-model="f.password" type="password" :autocomplete="mode === 'login' ? 'current-password' : 'new-password'" required minlength="10" />
        <div v-if="mode === 'signup'" class="hint">Minimaal 10 tekens.</div></div>
      <template v-if="mode === 'signup'">
        <div class="field"><label for="dn">Je naam</label><input id="dn" v-model="f.displayName" required /></div>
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
      <div class="row"><button type="submit" class="shrink">{{ mode === 'login' ? 'Inloggen' : 'Account aanmaken' }}</button>
        <button type="button" class="secondary shrink" @click="mode = mode === 'login' ? 'signup' : 'login'">{{ mode === 'login' ? 'Nieuw account' : 'Ik heb al een account' }}</button></div>
    </form>
  </div>
</template>
