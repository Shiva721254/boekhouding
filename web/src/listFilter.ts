import { computed, reactive, type Ref } from 'vue';
import { datum, euro, session } from './api';

export interface FilterState { text: string; status: string; from: string; to: string }
interface Fields { text: string[]; date: string; amount: string }

const empty = (): FilterState => ({ text: '', status: '', from: '', to: '' });
// Kept while the app is open, so a filter is still there after opening one item and going back. Per workspace.
const states = reactive<Record<string, FilterState>>({});

/** Lower case without accents: "Café" is found with "cafe". */
const plain = (s: string) => s.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

/** Filters a list that is already on the screen. Every word must occur somewhere: in the text fields, the date or the amount. */
export function useListFilter(name: string, list: Ref<any[]>, fields: Fields) {
  const key = `${session.workspaceId}:${name}`;
  states[key] ??= empty();
  const state = states[key]; // read back, so this is the reactive version
  const haystack = (r: any) => plain([...fields.text.map((f) => r[f] ?? ''), datum(r[fields.date]), euro(r[fields.amount]), euro(r[fields.amount]).replace(/\./g, '')].join(' '));
  const statuses = computed(() => [...new Set(list.value.map((r) => r.display_status as string))].sort());
  const active = computed(() => Object.values(state).some((v) => v.trim() !== ''));
  const shown = computed(() => {
    const words = plain(state.text).split(/\s+/).filter(Boolean);
    return list.value.filter((r) => {
      const date = String(r[fields.date]).slice(0, 10);
      if (state.status && r.display_status !== state.status) return false;
      if ((state.from && date < state.from) || (state.to && date > state.to)) return false;
      const text = words.length ? haystack(r) : '';
      return words.every((w) => text.includes(w));
    });
  });
  const clear = () => Object.assign(state, empty());
  return reactive({ state, statuses, active, shown, clear, total: computed(() => list.value.length) });
}
