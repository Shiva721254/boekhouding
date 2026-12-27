/** What the screen says about one queued message (invoice, reminder or quote). */
export const pending = (m: any) => m.status === 'queued' || m.status === 'sending';

export const mailStatus = (m: any) => m.status === 'sent' ? `verstuurd op ${new Date(m.finished_at).toLocaleString('nl-NL', { timeZone: 'Europe/Amsterdam', dateStyle: 'short', timeStyle: 'short' })}`
  : m.status !== 'failed' ? (m.attempts ? 'nog niet gelukt, we proberen het opnieuw' : 'wordt verstuurd')
  : m.failure === 'changed' ? 'niet verstuurd: het openstaande bedrag was intussen veranderd'
  : m.failure === 'unknown' ? 'onzeker: vraag je klant of de e-mail is aangekomen voordat je hem opnieuw verstuurt'
  : m.failure === 'login' ? 'niet verstuurd: inloggen bij de mailserver is geweigerd. Controleer het wachtwoord van de mailbox op de server en verstuur opnieuw'
  : m.failure === 'refused' ? 'geweigerd door de mailserver: controleer het e-mailadres' : 'niet gelukt: de mailserver was niet bereikbaar';
