import { ref } from 'vue';
import { api } from './api';

/** Whether the business takes part in the KOR today, and the treatment a new line starts with. */
export const korActive = ref(false);
export const standardVat = ref('NL_HIGH_21');

const labels = ref<Record<string, string>>({});
/** The Dutch name of a VAT code; loadTreatments fetches the names. */
export const vatLabel = (code: string) => labels.value[code] ?? code;

/** The VAT treatments to choose from. The KOR is only listed for a business that has set it up at Periodes en logboek. */
export async function loadTreatments(use: 'forSales' | 'forPurchases'): Promise<any[]> {
  const [meta, kor] = await Promise.all([api('GET', '/api/v1/meta'), api('GET', '/kor')]);
  labels.value = Object.fromEntries(meta.vatTreatments.map((t: any) => [t.code, t.label]));
  korActive.value = kor.active;
  standardVat.value = kor.active ? 'KOR' : 'NL_HIGH_21';
  return meta.vatTreatments.filter((t: any) => t[use] && (t.code !== 'KOR' || kor.periods.length > 0));
}
