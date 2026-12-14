# Werklog

Wat lokale AI (Hermes) in deze repo gedaan heeft. Nieuwste bovenaan. Voeg per afgeronde wijziging één
blok toe in precies deze vorm, en pas oudere blokken nooit aan.

```
## JJJJ-MM-DD UU:MM — korte titel (versie)
- Wie: Hermes, met welk model (bijvoorbeeld qwen3.6-35b-a3b)
- Tak: model/...
- Opdracht: wat de gebruiker vroeg, in zijn eigen woorden
- Gedaan: wat er veranderd is en waarom
- Bestanden: welke bestanden aangepast, nieuw of verwijderd
- Gebouwd: ja / nee / BOUWT NIET (met de foutmelding)
- Getest: wat je zelf geprobeerd hebt, of "niet getest"
- Twijfels: waar je niet zeker van bent, wat je overgeslagen hebt, wat de gebruiker moet nakijken
```

---

## 2026-12-14 21:20 — Grootte van de modellen: /api/settings/models/details (0.1.0.51)
- Wie: Claude
- Tak: claude/2026-12-14-modelgroottes
- Opdracht: "Kun je ook aangeven of het model geheel in VRAM past."
- Gedaan: nieuwe vraag die per model op de ingestelde AI-server de bytes op schijf en het aantal parameters geeft (LM Studio /api/v1/models, Ollama /api/tags). De Brug gebruikt dit op Broker › Modellen.
- Bestanden: nieuw ModelGroottes.cs; aangepast Program.cs, Jabasoft.Broker.csproj, WERKLOG.md
- Gebouwd: ja
- Getest: herstart via de aanmeldtaak; de vraag gaf alle 17 modellen van LM Studio. Niet getest met Ollama.
- Twijfels: geen.

## 2026-12-14 19:00 — Voorrang per onderdeel, geladen model afmaken, "Neem nu" (0.1.0.50)
- Wie: Claude
- Tak: claude/2026-12-14-neemnu
- Opdracht: "bij voorrang binnen jabasoft wil ik bv ook chat, images, film enz. kunnen kiezen ... Wel rekening houden met modelwijziging. met uitzondering van film eerst alles van het model afmaken. EN bij Nu bezig een optie in de wachtrij take now."
- Gedaan: voorrang kan ook op "Brug: Chat", "Brug: Beelden", "Brug: Video" of "Brug: Film". Wisselt de voorrang van model, dan gaat eerst wat voor het geladen model al klaarstond (films niet). Nieuw: POST /api/beeldwachtrij/{id}/neemnu en /api/queue/{id}/neemnu. De stand van de beeldrij geeft per wachtende opdracht Beurt, Laag en NeemNu.
- Bestanden: aangepast Voorrang.cs, RequestGate.cs, BeeldWachtrij.cs, BeeldOpdrachtStore.cs, BeeldWachtrijEndpoints.cs, ComfyBeheer.cs, Program.cs
- Gebouwd: compileert; het kopiëren van de exe mislukte omdat de broker en de tray draaiden
- Getest: de regels van de poort in een los proefproject met nagemaakte buren (6 gevallen, 3 keer goed). De keuze in de beeldrij en de adressen niet live.
- Twijfels: na een herstart nalopen met echte beelden en een chatvraag. "Behalve film" is gelezen als: wachtende films hoeven niet eerst af.

## 2026-12-14 12:33 — Beeldwachtrij: films en de losse knoppen; /api/beurt vervallen (0.1.0.49)
- Wie: Claude
- Tak: claude/2026-12-14-wachtrij-film
- Opdracht: "Ja bouw het" (stap 4 van het plan beeldwachtrij)
- Gedaan: drie nieuwe soorten opdracht: "film" (cast en dan de film, verhuisd uit de Brug), "service" (een opdracht voor de beeldservice zoals een scherm hem samenstelt) en "comfy" (een werkstroom). Een losse knop gaat vóór de reeks, loopt ook als die stilstaat en vervalt als er 30 s niemand naar vraagt terwijl hij wacht. Een film geeft na de sleutelbeelden de kaart terug. Nieuw adres GET /api/beeldwachtrij/{id}/stand. Staat de ComfyUI-werkplaats open, dan gaat eerst wat daarin kan. /api/beurt en BeeldBeurten zijn vervallen: de Brug van vóór 2.0.0.130 kan er geen beelden meer mee maken.
- Bestanden: nieuw BeeldWachtrij.Film.cs; verwijderd BeeldBeurten.cs, BeurtEndpoints.cs; aangepast BeeldWachtrij.cs, BeeldWachtrij.Soorten.cs, BeeldOpdrachtStore.cs, BeeldService.cs, BeeldWachtrijEndpoints.cs, BeeldKaart.cs, Program.cs
- Gebouwd: ja
- Getest: niet live; de broker moet eerst herstart worden.
- Twijfels: een film die door een herstart van de broker wordt onderbroken, begint na Hervat opnieuw met de scènes zoals ze bij het klaarzetten waren. Geen nieuwe tabellen; de opdracht staat in de bestaande kolom Details.
## 2026-12-14 11:23 — Video, prompts en Beeld naar tekst in de beeldwachtrij (0.1.0.48)
- Wie: Claude
- Tak: claude/2026-12-14-wachtrij-video
- Opdracht: "Ja, begin met stap 3"
- Gedaan: de beeldwachtrij neemt naast beelden ook video's, prompts en beschrijvingen aan. De broker voert beide videofasen in een keer uit (ComfyUI blijft ertussen aan), tekent bij Tekst naar video eerst het beginbeeld en zet de video zelf in de galerij. Prompts en beschrijvingen vraagt hij aan het taalmodel; de Brug levert de instructies mee. Bij een modelwissel gaat een wachtende prompt eerst. De MCP-tool video gaat nu ook door de wachtrij. Nieuw: POST /api/beeldwachtrij/{id}/annuleer (stoppen zonder de rij te pauzeren). Nieuwe tabel dbo.BeeldOpdrachtDetails (wordt bij het starten aangemaakt, zie BeeldOpdrachtStore.cs).
- Bestanden: BeeldWachtrij.cs, BeeldWachtrij.Soorten.cs (nieuw), BeeldOpdrachtStore.cs, BeeldWachtrijEndpoints.cs, BeeldService.cs, ComfyBeheer.cs, VideoTools.cs, Jabasoft.Broker.csproj
- Gebouwd: ja (Release)
- Getest: nog niet; eerst de broker herstarten
- Twijfels: een video houdt de beurt nu over beide fasen vast, dus een chatvraag komt er niet meer tussen.

## 2026-12-14 — Teken zonder modelkeuze wisselt nu ook van model (0.1.0.47)
- Wie: Claude
- Tak: claude/2026-12-14-beeldwachtrij
- Opdracht: testen van stap 2 na de herstart ("Broker is herstart")
- Gedaan: een opdracht zonder beeldmodel vergeleek niet met het geladen model, waardoor de service het standaardmodel
  erbij laadde. Nu vergelijkt hij met het standaardmodel van de service.
- Bestanden: BeeldService.cs
- Gebouwd: ja (Release, 0 waarschuwingen)
- Getest: met 0.1.0.46: reeks loopt door met de Brug dicht, teken gaat voor de wachtende reeks, beelden in de galerij.
  Deze herstelling zelf is nog niet live getest.
- Twijfels: de broker moet nog een keer herstart worden.

## 2026-12-14 — Losse beelden in een eigen beeldwachtrij (0.1.0.46)
- Wie: Claude
- Tak: claude/2026-12-14-beeldwachtrij
- Opdracht: "Ja, begin met stap 2" (plan beeldwachtrij: losse beelden via de broker)
- Gedaan: nieuwe wachtrij /api/beeldwachtrij met planner (voorrang, dan wie wacht, dan het geladen model, dan de
  volgorde), bewaard in de nieuwe tabel JabasoftBroker.dbo.BeeldOpdrachten (aangemaakt door BeeldOpdrachtStore).
  De broker start de beeldservice zelf met de uitvoermap van de Brug. teken gaat door dezelfde rij.
- Bestanden: nieuw BeeldWachtrij.cs, BeeldWachtrijEndpoints.cs, BeeldOpdrachtStore.cs, BeeldService.cs; aangepast
  BeeldTools.cs, AiWachtrij.cs, Program.cs
- Gebouwd: ja (Release, 0 waarschuwingen)
- Getest: nog niet live; de broker moet door de gebruiker herstart worden.
- Twijfels: na een herstart komt een wachtende reeks gepauzeerd terug, tot Hervat of een nieuwe opdracht.

## 2026-12-14 — vertaalModel in de instellingen, Goose eruit (0.1.0.45)
- Wie: Claude
- Tak: claude/2026-12-14-vertaalmodel-zonder-goose
- Opdracht: "Verbeter / vertaal werkt niet goed. Maak deze ook instelbaar bij modellen. Verwijder alles van Goose"
- Gedaan: VertaalModel wordt bewaard. GooseConfigStore.cs, /api/goose en /goose/v1 verwijderd; HermesProxy werkt
  alleen nog met de Hermes-grenzen. Beschrijving van de aanmeldtaak aangepast. Verbruik van Goose in de database
  is niet gewist.
- Bestanden: zie de commit (samen met Jabasoft.Base, zelfde taknaam)
- Gebouwd: ja (Release, 0 waarschuwingen)
- Getest: niet live; de broker moet door de gebruiker herstart worden.
- Twijfels: Hermes via de broker is na deze wijziging nog niet in gebruik geprobeerd.

## 2026-12-14 — Voorrang voor één applicatie (0.1.0.44)
- Wie: Claude
- Tak: claude/2026-12-14-voorrang (vanaf model/2026-12-13-context-per-model)
- Opdracht: "Ik wil in de broker ook aan kunnen geven welke applicatie voorrang heeft. Zodat als ik daar mee werk dat
  er hier rekening mee ghouden word"
- Gedaan: één applicatie (Brug, Hermes of Claude) kan voorrang krijgen. Wacht zij, dan begint er niets anders; na haar
  laatste vraag begint er 5 minuten (instelbaar) niets dat haar model uit het geheugen haalt. Lopend werk wordt niet
  afgebroken. De beeldservice wordt nu samen met de beurt genomen, zodat een wachtende opdracht hem niet bezet houdt.
  "teken" en "video" staan op naam van wie ze aanroept; Hermes krijgt daarvoor een kopregel in zijn instellingen.
  Instelling in %PROGRAMDATA%\Jabasoft\voorrang.json; GET/PUT /api/voorrang.
- Bestanden: Voorrang.cs, McpAanroeper.cs (nieuw), RequestGate.cs, BeeldBeurten.cs, BeeldTools.cs, VideoTools.cs,
  BeeldKaart.cs, ComfyBeheer.cs, HermesProxy.cs, HermesConfigStore.cs, Program.cs, Jabasoft.Broker.csproj
- Gebouwd: ja (Release, omdat de broker draaide)
- Getest: 18 proeven op de echte RequestGate en Voorrang (met namaak eromheen), allemaal goed. De broker zelf is niet
  herstart; herkennen van Claude en Hermes bij "teken"/"video" is nog niet live gecontroleerd.
- Twijfels: binnen dezelfde rang is de volgorde zoals voorheen, niet strikt op binnenkomst. Claude wordt aan de
  User-Agent herkend. Hermes geeft zijn naam pas door nadat de Hermes-kaart met Jabasoft-tools opnieuw is opgeslagen.

## 2026-12-13 — Vaste context per model (0.1.0.43)
- Wie: Claude
- Tak: model/2026-12-13-context-per-model
- Opdracht: "Ik wil nog steeds 1 model tegelijk geladen hebben. (...) Het onderste uit de kan per model."
- Gedaan: de broker laadt een model meteen met de grootste context die op de RTX 4070 SUPER + 2060 past
  (LM Studio op "Priority order"). Lukt dat niet, dan met wat de aanvraag nodig heeft. Een langer gesprek binnen
  die grens herlaadt niet meer. Nog steeds één groot model tegelijk.
- Bestanden: LmStudioContext.cs, Program.cs, appsettings.json (LmStudio:VasteContext), Jabasoft.Broker.csproj
- Gebouwd: ja (naar een aparte map, omdat de broker draaide)
- Getest: ZorgVoorAsync echt tegen LM Studio gedraaid (vaste context, niet herladen, terugvallen, model zonder
  vaste context). De broker zelf is niet gestart.
- Twijfels: de waarden gelden voor deze twee videokaarten en "Priority order"; bij een andere verdeling of kaart
  opnieuw meten. qwen3.8-27b en magistral-small blijven onder de 64K die Hermes vraagt.

---
