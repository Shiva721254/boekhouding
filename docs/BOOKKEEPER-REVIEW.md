# Reviewpakket voor de boekhouder – Boekhouding

Pakket van 12 december 2026, door de eigenaar aan de boekhouder gestuurd. Vragen die er later bij kwamen (rekening 1830 en de nummerreeksen voor eigen rekeningen) staan in [HANDOVER.md](../HANDOVER.md), net als de antwoorden die de eigenaar op 28 december 2026 heeft aangeleverd. De tekst hieronder is die van 12 december en is daarna niet bijgewerkt; de afronding van de btw-aangifte (V2) is inmiddels gebouwd.

## Doel en gebruik

Dit pakket vraagt een boekhouder (of docent bedrijfsadministratie) om de boekingsregels van de software te controleren, vóórdat er echte klanten mee werken. Alle voorbeelden gebruiken verzonnen gegevens.

**Wat u controleert:** per voorbeeld de verwachte journaalpost (rekening, debet, credit) en de uitkomst (openstaand bedrag, saldo, btw-rubriek). Klopt een regel niet, noteer dan wat het wel moet zijn.

**Hoe de voorbeelden zijn gemaakt:** de verwachte uitkomsten zijn met de hand afgeleid, vóórdat de code werd geschreven. Ze staan in de map `tests/fixtures/` van de repository. De software wordt automatisch tegen deze bestanden getest (95 tests, alle geslaagd op 12-12-2026).

**Notatie:** bedragen in euro. Een journaalpost staat als tabel: rekening, debet, credit. Datums zijn dd-mm-jjjj.

**Wat u niet hoeft te doen:** de code lezen. Alleen de boekhoudkundige uitkomst telt.

Uw antwoorden kunt u kwijt in de checklist onderaan, of als opmerking direct bij de tekst.

## Uitgangspunten

De software boekt dubbel, met een vast standaard-rekeningschema en één boekingsroute. Geboekte posten worden nooit gewijzigd: een correctie is altijd een nieuwe, tegengestelde boeking.

### Rekeningschema (standaard, nog niet gekoppeld aan RGS)

| Rekening | Naam | Soort |
|---|---|---|
| 0500 | Eigen vermogen | Eigen vermogen |
| 0510 | Privéstortingen en -opnamen | Eigen vermogen |
| 0900 | Resultaat lopend boekjaar (afsluiting) | Eigen vermogen |
| 0990 | Tussenrekening beginbalans | Eigen vermogen |
| 1000 | Bank | Activa |
| 1090 | Kruisposten bank (te verwerken) | Activa |
| 1300 | Debiteuren | Activa |
| 1600 | Crediteuren | Passiva |
| 1810 | Af te dragen btw | Passiva |
| 1820 | Te vorderen btw (voorbelasting) | Activa |
| 4100 | Huisvestingskosten | Kosten |
| 4500 | Kantoorkosten | Kosten |
| 4600 | Reis- en verblijfkosten | Kosten |
| 4700 | Software en abonnementen | Kosten |
| 4900 | Algemene kosten | Kosten |
| 8000 | Omzet dienstverlening | Opbrengsten |

### Boekingsregels

| Gebeurtenis | Debet | Credit |
|---|---|---|
| Verkoopfactuur uitreiken | 1300 Debiteuren (incl. btw) | 8000 Omzet (excl. btw), 1810 Af te dragen btw |
| Inkoopfactuur boeken | Kostenrekening (excl. btw), 1820 Voorbelasting | 1600 Crediteuren (incl. btw) |
| Bankregel inlezen: ontvangst | 1000 Bank | 1090 Kruisposten |
| Bankregel inlezen: betaling | 1090 Kruisposten | 1000 Bank |
| Ontvangst koppelen aan verkoopfactuur | 1090 Kruisposten | 1300 Debiteuren |
| Betaling koppelen aan inkoopfactuur | 1600 Crediteuren | 1090 Kruisposten |
| Terugbetaling aan klant koppelen | 1300 Debiteuren | 1090 Kruisposten |
| Koppeling terugdraaien | Omgekeerd aan de koppeling, met reden en datum |  |

Elke bankregel gaat eerst naar **1090 Kruisposten**. Pas bij het koppelen gaat het bedrag naar Debiteuren of Crediteuren. Een bedrag dat nog niet is uitgezocht blijft zo zichtbaar op 1090.

### Btw

Ingeschakeld: 21% (rubriek 1a, voorbelasting 5b) en 9% (rubriek 1b, voorbelasting 5b).

Sinds 27 december 2026 ook ingeschakeld, op basis van de gepubliceerde regels van de Belastingdienst en nog te controleren: inkoop uit het buitenland en naar ons verlegde btw (2a, 4a, 4b), btw verlegd bij verkoop (1e) en diensten aan ondernemers in de EU (3b, met ICP-lijst).

Geblokkeerd met uitleg: vrijgesteld, 0% en OSS. De KOR werkt sinds 27 december 2026 (geen btw op verkoop, geen aftrek, grens van € 20.000). De software weigert deze tot de regels zijn gecontroleerd.

**Afronding:** rekenkundig op 2 decimalen (0,005 gaat omhoog). Per administratie wordt één keer gekozen: afronden **per factuur** (op het totaal) of **per regel**. Die keuze ligt daarna vast en wordt op elke uitgereikte factuur bewaard; een creditnota gebruikt de methode van de oorspronkelijke factuur. Bron: [Belastingdienst – Btw-bedrag afronden](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/facturen_maken/btw-bedrag_afronden).

## Uitgewerkte voorbeelden: verkoop, bank en inkoop

Alle bedragen zijn synthetisch (testgegevens). Elk voorbeeld is vóór het programmeren met de hand uitgerekend; de geautomatiseerde test controleert dat de software precies deze boekingen maakt.

### Voorbeeld 1 – Verkoopfactuur, deelbetaling en terugdraaien (maart 2026)

Factuur 2026-0001: 10 × € 100,00 advieswerk, 21% btw. Netto € 1.000,00, btw € 210,00, totaal € 1.210,00.

| Stap | Debet | Credit |
|---|---|---|
| Factuur uitreiken | 1300 Debiteuren € 1.210,00 | 8000 Omzet € 1.000,00 · 1810 Af te dragen btw € 210,00 |
| Bankregel inlezen: ontvangst € 484,00 | 1000 Bank € 484,00 | 1090 Kruisposten € 484,00 |
| Ontvangst koppelen aan de factuur | 1090 Kruisposten € 484,00 | 1300 Debiteuren € 484,00 |
| Koppeling terugdraaien (verkeerde klant) | 1300 Debiteuren € 484,00 | 1090 Kruisposten € 484,00 |

Na het koppelen staat er nog € 726,00 open en is de status “deels betaald”. Na het terugdraaien staat er weer € 1.210,00 open en staat de € 484,00 weer op 1090 Kruisposten.

### Voorbeeld 2 – Inkoopfactuur en btw-aangifte maart

Inkoopfactuur kantoorartikelen: netto € 100,00 + 21% btw € 21,00 = € 121,00.

| Debet | Credit |
|---|---|
| 4500 Kantoorkosten € 100,00 · 1820 Voorbelasting € 21,00 | 1600 Crediteuren € 121,00 |

**Btw-overzicht maart 2026 (voorbeeld 1 vóór terugdraaien + voorbeeld 2):**

| Rubriek | Omzet | Btw |
|---|---|---|
| 1a Leveringen/diensten belast met hoog tarief | € 1.000,00 | € 210,00 |
| 5b Voorbelasting |  | € 21,00 |
| **Te betalen** |  | **€ 189,00** |

Winst-en-verliesrekening maart: omzet € 1.000,00, kosten € 100,00, resultaat € 900,00. Balans 31-03-2026: activa € 1.231,00, passiva € 331,00, eigen vermogen (incl. resultaat) € 900,00. Proefbalans debet = credit = € 2.783,00.

### Voorbeeld 3 – Inkoopfactuur in twee delen betalen

Inkoopfactuur A-1: € 100,00 + € 21,00 btw = € 121,00.

| Stap | Debet | Credit |
|---|---|---|
| Bankregel inlezen: betaling € 121,00 | 1090 Kruisposten € 121,00 | 1000 Bank € 121,00 |
| € 50,00 koppelen aan A-1 | 1600 Crediteuren € 50,00 | 1090 Kruisposten € 50,00 |
| € 71,00 koppelen aan A-1 | 1600 Crediteuren € 71,00 | 1090 Kruisposten € 71,00 |
| Koppeling van € 71,00 terugdraaien | 1090 Kruisposten € 71,00 | 1600 Crediteuren € 71,00 |

Na beide koppelingen is A-1 “betaald”. Na het terugdraaien staat er weer € 71,00 open.

## Creditnota's, terugbetalingen en beginbalans

### Voorbeeld 4 – Gedeeltelijke creditnota's

Factuur 2026-0001 met twee regels: 10 × € 100,00 advieswerk (21%) en 2 × € 25,00 handboek (9%). Netto € 1.050,00, btw € 214,50 (€ 210,00 + € 4,50), totaal € 1.264,50. Een creditnota verwijst altijd naar de oorspronkelijke factuur en krijgt een eigen, doorlopend nummer.

| Stap | Debet | Credit | Openstaand daarna |
|---|---|---|---|
| Factuur uitreiken | 1300 € 1.264,50 | 8000 € 1.050,00 · 1810 € 214,50 | € 1.264,50 |
| Creditnota 2026-0002: 2 uur advieswerk | 8000 € 200,00 · 1810 € 42,00 | 1300 € 242,00 | € 1.022,50 |
| Ontvangst € 500,00 gekoppeld | (zie voorbeeld 1) |  | € 522,50 (deels betaald) |
| Creditnota 2026-0003: beide handboeken | 8000 € 50,00 · 1810 € 4,50 | 1300 € 54,50 | € 468,00 |
| Ontvangst terugdraaien |  |  | € 968,00 |
| Creditnota 2026-0004: de rest | 8000 € 800,00 · 1810 € 168,00 | 1300 € 968,00 | € 0,00 (gecrediteerd) |

De software weigert met uitleg: meer crediteren dan er nog op een regel staat (CREDIT_EXCEEDS_REMAINING), meer crediteren dan er nog openstaat terwijl er al betaald is (CREDIT_EXCEEDS_OUTSTANDING; zie terugbetaling hieronder) en een tweede creditnota op een volledig gecrediteerde factuur (NOTHING_TO_CREDIT). Een geweigerde creditnota verbruikt geen nummer.

### Voorbeeld 5 – Afronding bij gedeeltelijk crediteren

Afronding per factuur, 3 × € 3,35 tegen 21%:

- Factuur: netto € 10,05 × 21% = € 2,1105 → btw **€ 2,11**, totaal € 12,16.

- Creditnota 1 stuk: € 3,35 × 21% = € 0,7035 → **€ 0,70** (totaal –€ 4,05).

- Nog een creditnota 1 stuk: weer **€ 0,70**.

- Laatste creditnota (de rest): neemt het afrondingsverschil, btw **€ 0,71** (totaal –€ 4,06).

Resultaat: openstaand € 0,00 en rubriek 1a netto precies € 0,00. Zonder deze regel zou er € 0,01 btw blijven staan.

### Voorbeeld 6 – Terugbetaling na creditnota op een betaalde factuur

Factuur 2026-0001 (€ 1.210,00) is volledig betaald. Op 18-03-2026 volgt creditnota 2026-0002 voor 2 uur (–€ 242,00) met de keuze “terugbetalen”. Het saldo van de klant wordt –€ 242,00: wij zijn de klant geld schuldig, status “te restitueren”. Zonder die keuze weigert de software de creditnota.

| Stap | Debet | Credit |
|---|---|---|
| Bankregel inlezen: uitgaande betaling € 242,00 (20-03) | 1090 Kruisposten € 242,00 | 1000 Bank € 242,00 |
| Betaling koppelen als terugbetaling | 1300 Debiteuren € 242,00 | 1090 Kruisposten € 242,00 |
| Terugbetaling terugdraaien | 1090 Kruisposten € 242,00 | 1300 Debiteuren € 242,00 |

Na de terugbetaling: openstaand € 0,00, status “betaald”, debiteuren en kruisposten € 0,00, bank € 968,00. Btw maart rubriek 1a: omzet € 800,00, btw € 168,00. De software weigert een terugbetaling die hoger is dan het verschuldigde bedrag of waar niets verschuldigd is.

### Voorbeeld 7 – Overstap: openstaande posten en beginbalans (1-1-2026)

Bij een overstap uit een ander pakket worden openstaande facturen per stuk ingevoerd, tegen **0990 Tussenrekening beginbalans** en **zonder btw** (die is al in het oude pakket aangegeven).

| Openstaande post | Debet | Credit |
|---|---|---|
| Verkoopfactuur F-2025-117, € 605,00 | 1300 Debiteuren € 605,00 | 0990 € 605,00 |
| Inkoopfactuur INK-9931, € 242,00 | 0990 € 242,00 | 1600 Crediteuren € 242,00 |

Daarna staat 0990 op € 363,00 credit. De beginbalans maakt 0990 weer nul:

| Debet | Credit |
|---|---|
| 1000 Bank € 1.500,00 · 0990 € 363,00 | 0500 Eigen vermogen € 1.863,00 |

In de beginbalans zelf mogen 1300 en 1600 niet voorkomen (die lopen via de losse posten). Dubbele invoer wordt geweigerd. De posten verschijnen in de ouderdomsanalyse en kunnen gewoon via de bank worden afgeletterd. Balans 31-01-2026: activa € 1.863,00, eigen vermogen € 1.863,00; btw januari € 0,00.

## Jaarafsluiting en bewaartermijn

### Voorbeeld 8 – Jaarafsluiting 2025

Gegevens 2025: verkoopfactuur € 1.000,00 + 21% (ontvangen 20-03), inkoop B-1 kantoorkosten € 100,00 + € 21,00, inkoop B-2 software € 50,00 + € 10,50. Resultaat € 850,00.

Afsluitboeking op 31-12-2025: alle opbrengst- en kostenrekeningen naar nul, tegen 0900.

| Debet | Credit |
|---|---|
| 8000 Omzet € 1.000,00 | 4500 Kantoorkosten € 100,00 · 4700 Software € 50,00 · 0900 Resultaat € 850,00 |

**Blokkeert:** jaar nog niet voorbij; vorig jaar met boekingen niet afgesloten; 1090 Kruisposten niet nul (bankregels nog niet gekoppeld, BANK_ITEMS_OPEN); 0990 niet nul; al afgesloten.

**Waarschuwt alleen:** conceptfacturen met een datum in het jaar.

Na afsluiten: alle 12 perioden van 2025 zijn gesloten, 2026 bestaat, boeken in 2025 wordt geweigerd. De winst-en-verliesrekening 2025 negeert de afsluitboeking en toont dus nog steeds € 850,00. Balans 31-12-2025: activa € 1.241,50, passiva € 391,50, 0900 € 850,00.

Heropenen mag alleen de eigenaar, met een reden: er komt een tegenboeking op 31-12 en de perioden gaan weer open. Een boekhouder mag wel afsluiten, niet heropenen.

### Bewaartermijn (besluit eigenaar)

Termijn: **7 jaar**, **10 jaar** voor gegevens over onroerende zaken. Gerekend vanaf het einde van het jaar waarin een dossier voor het laatst is geboekt, en alleen voor afgehandelde dossiers in een afgesloten jaar.

Daarna verwijdert de software automatisch de persoonsgegevens en omschrijvingen (anonimiseren). **Bedragen, rekeningen en datums blijven staan**, zodat de proefbalans en eerdere rapporten kloppen.

Een bewaarstop (bijv. bij een controle of geschil) houdt het wissen tegen.

Standaard is alleen 4100 Huisvestingskosten gemarkeerd (10 jaar); de eigenaar kan dit per rekening wijzigen.

## Open vragen voor de reviewer

**V1 – Resultaat naar 0900 of direct naar 0500?** De software boekt het jaarresultaat naar 0900 “Resultaat lopend boekjaar (afsluiting)” en laat het daar staan. Alternatief: direct naar 0500 Eigen vermogen, of 0900 later met een aparte resultaatverdeling naar 0500 boeken. Welke werkwijze past bij een eenmanszaak / bv en bij uw jaarwerk? Sinds 27 december 2026: na het afsluiten kan een eenmanszaak 0900 en 0510 met één knop naar 0500 boeken, op 1 januari van het volgende jaar.

**V2 – Afronding van de btw-aangifte op hele euro's (D-VAT-3).** In de aangifte omzetbelasting staan bedragen in hele euro's. De software rondt in het overzicht nu als concept naar beneden af (in het voordeel van de ondernemer), maar dit is **niet** bevestigd met een bron. Klopt dit, en geldt het voor omzet én btw per rubriek?

**V3 – Bewaartermijn 7/10 jaar en automatisch anonimiseren.** Is 7 jaar (10 jaar voor onroerende zaken) vanaf het einde van het jaar van laatste boeking juist? Is anonimiseren met behoud van bedragen voldoende, of moeten er stukken (pdf's van facturen) langer of korter bewaard blijven?

**V4 – Wat valt onder “onroerende zaken”?** De eigenaar heeft op 27 december 2026 besloten huur (4100) uit voorzichtigheid 10 jaar te bewaren. Welke andere rekeningen of dossiers zou u wel zo markeren (bijv. aankoop of verbouwing van een pand)?

**V5 – Afronding per factuur of per regel.** De standaard is per factuur. Is de regel “laatste creditnota neemt het afrondingsverschil” (voorbeeld 5) voor u acceptabel?

**V6 – Openstaande posten zonder btw via 0990.** Akkoord met de werkwijze in voorbeeld 7?

## Checklist voor de reviewer

Vul per regel in of u akkoord bent en zet eventuele opmerkingen erbij. U kunt ook direct in dit document een opmerking plaatsen.

| # | Onderwerp | Akkoord (ja / nee / n.v.t.) | Opmerking reviewer |
|---|---|---|---|
| 1 | Rekeningschema en boekingsregels (Uitgangspunten) |  |  |
| 2 | Btw 21% en 9%, rubrieken 1a, 1b en 5b |  |  |
| 3 | Rekenkundig afronden, één methode per administratie |  |  |
| 4 | Voorbeeld 1: factuur, deelbetaling, terugdraaien |  |  |
| 5 | Voorbeeld 2: inkoop en btw-aangifte maart |  |  |
| 6 | Voorbeeld 3: inkoop in delen betalen |  |  |
| 7 | Voorbeeld 4: gedeeltelijke creditnota's |  |  |
| 8 | Voorbeeld 5: afrondingsverschil bij laatste creditnota (V5) |  |  |
| 9 | Voorbeeld 6: terugbetaling aan klant |  |  |
| 10 | Voorbeeld 7: openstaande posten en beginbalans via 0990 (V6) |  |  |
| 11 | Voorbeeld 8: jaarafsluiting, blokkades en heropenen |  |  |
| 12 | V1: resultaat naar 0900 of 0500 |  |  |
| 13 | V2: hele euro's in de btw-aangifte |  |  |
| 14 | V3: bewaartermijn 7/10 jaar en anonimiseren |  |  |
| 15 | V4: wat telt als onroerende zaak |  |  |
| 16 | Geblokkeerde gevallen (vrijgesteld, 0%, OSS) terecht geblokkeerd |  |  |

**Naam reviewer:** …………………………

**Functie (boekhouder / docent):** …………………………

**Datum:** …………………………

**Handtekening:** …………………………
