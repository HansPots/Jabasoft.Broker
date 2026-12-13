# Werklog

Wat lokale AI (Goose, Hermes) in deze repo gedaan heeft. Nieuwste bovenaan. Voeg per afgeronde wijziging één
blok toe in precies deze vorm, en pas oudere blokken nooit aan.

```
## JJJJ-MM-DD UU:MM — korte titel (versie)
- Wie: Goose of Hermes, met welk model (bijvoorbeeld qwen3.6-35b-a3b)
- Tak: model/...
- Opdracht: wat de gebruiker vroeg, in zijn eigen woorden
- Gedaan: wat er veranderd is en waarom
- Bestanden: welke bestanden aangepast, nieuw of verwijderd
- Gebouwd: ja / nee / BOUWT NIET (met de foutmelding)
- Getest: wat je zelf geprobeerd hebt, of "niet getest"
- Twijfels: waar je niet zeker van bent, wat je overgeslagen hebt, wat de gebruiker moet nakijken
```

---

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
