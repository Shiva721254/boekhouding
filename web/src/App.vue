<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import { api, session } from './api';
import Login from './views/Login.vue';
import Dashboard from './views/Dashboard.vue';
import Invoices from './views/Invoices.vue';
import Bank from './views/Bank.vue';
import Purchases from './views/Purchases.vue';
import Reports from './views/Reports.vue';
import Settings from './views/Settings.vue';
import Parties from './views/Parties.vue';
import Opening from './views/Opening.vue';
import Security from './views/Security.vue';
import MfaEnroll from './views/MfaEnroll.vue';

const route = ref(location.hash.slice(1) || 'overzicht');
window.addEventListener('hashchange', () => { route.value = location.hash.slice(1) || 'overzicht'; document.getElementById('main')?.focus(); });

const pages: Record<string, { title: string; comp: any }> = {
  overzicht: { title: 'Overzicht', comp: Dashboard },
  facturen: { title: 'Facturen', comp: Invoices },
  bank: { title: 'Bank', comp: Bank },
  inkoop: { title: 'Inkoop', comp: Purchases },
  relaties: { title: 'Relaties', comp: Parties },
  rapporten: { title: 'Rapporten', comp: Reports },
  beginbalans: { title: 'Beginbalans', comp: Opening },
  instellingen: { title: 'Periodes en logboek', comp: Settings },
  beveiliging: { title: 'Beveiliging', comp: Security },
};
const mfaSetupRequired = ref(false);
const page = computed(() => pages[route.value.split('/')[0]] ?? pages.overzicht);

async function loadMe() {
  try {
    const me = await api('GET', '/api/v1/me');
    session.csrf = me.csrfToken; session.displayName = me.displayName; mfaSetupRequired.value = me.mfaSetupRequired;
    session.workspaceId = session.workspaceId || me.workspaces[0]?.id || '';
    session.role = me.workspaces.find((w: any) => w.id === session.workspaceId)?.role ?? '';
  } catch { session.csrf = ''; }
  session.loaded = true;
}
async function logout() { await api('POST', '/api/v1/auth/logout'); session.csrf = ''; session.workspaceId = ''; mfaSetupRequired.value = false; }
onMounted(loadMe);
</script>

<template>
  <a class="skip" href="#main">Naar de inhoud</a>
  <main v-if="session.loaded && session.csrf && mfaSetupRequired" id="main" tabindex="-1"><MfaEnroll @done="loadMe" @logout="logout" /></main>
  <template v-else-if="session.loaded && session.csrf && session.workspaceId">
    <header class="top">
      <span class="brand">Boekhouding</span>
      <nav class="main" aria-label="Hoofdmenu">
        <a v-for="(p, k) in pages" :key="k" :href="`#${k}`" :aria-current="page === p ? 'page' : undefined">{{ p.title }}</a>
      </nav>
      <span class="who">{{ session.displayName }} ({{ session.role }}) · <button class="secondary" @click="logout">Uitloggen</button></span>
    </header>
    <main id="main" tabindex="-1">
      <component :is="page.comp" :key="route" :route="route" />
    </main>
  </template>
  <main v-else-if="session.loaded" id="main" tabindex="-1"><Login @done="loadMe" /></main>
</template>
