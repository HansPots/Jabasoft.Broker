# Jabasoft.Broker — regels voor lokale AI (Goose, Hermes)

Dit project hoort bij Jabasoft. De volledige regels staan in `C:\Repos\Jabasoft.Brug\AGENTS.md`; lees die
eerst. Ze gelden hier ook, met deze verschillen:

- Hoofdtak is `feature/een-applicatie`: maak je eigen tak daarvandaan
  (`git switch feature/een-applicatie`, dan `git switch -c model/JJJJ-MM-DD-korte-omschrijving`).
  Nooit rechtstreeks op `feature/een-applicatie`, `main` of `master` werken.
- Bouwen/controleren: `dotnet build Jabasoft.Broker.slnx -c Debug`. Start de broker NOOIT zelf (ook niet om te testen); de gebruiker herstart hem.
- Versie: verhoog het laatste cijfer van `<Version>` in `Jabasoft.Broker.csproj`.
- Werklog: `WERKLOG.md` in deze map, in dezelfde vorm als in de Brug.
- Bij de broker hoort ook `Jabasoft.Base` (de broker verwijst ernaar); een wijziging daar is een aparte tak in die repo.

De tag `terugzetpunt-2026-12-10` is het vaste terugzetpunt. Raak hem nooit aan.
