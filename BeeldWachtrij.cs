using Jabasoft.Base.AiBroker;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// Hoe de beeldwachtrij ervoor staat: gepauzeerd of niet, en alle opdrachten op volgorde. <paramref name="Gemengd"/>
/// zegt dat deze broker ook video's, prompts en beschrijvingen aanneemt: een oudere zou die als beeld tekenen.
/// </summary>
internal sealed record BeeldWachtrijStand(bool Gepauzeerd, IReadOnlyList<BeeldOpdrachtRegel> Opdrachten, bool Gemengd = true);

/// <summary>
/// De beeldwachtrij van de broker: losse beelden, video's, prompts en beschrijvingen van de Brug, Hermes en Claude in
/// één rij, die ook doorloopt als de Brug dicht is. Wat elke soort doet staat in BeeldWachtrij.Soorten.cs. De planner
/// kiest telkens de volgende opdracht:
/// <list type="number">
/// <item>van de applicatie met voorrang;</item>
/// <item>waar iemand op zit te wachten (alles wat niet de reeks van de Brug is);</item>
/// <item>voor het model dat al geladen is (als "per model groeperen" aan staat);</item>
/// <item>moet er toch van model gewisseld worden, dan eerst een wachtende prompt;</item>
/// <item>op volgorde van de lijst.</item>
/// </list>
/// De gekozen opdracht vraagt de beurt op de videokaart (<see cref="RequestGate"/>) en staat dan in Nu bezig. Komt er
/// intussen iets binnen dat voor moet, dan ziet hij van die beurt af en kiest opnieuw.
/// Na een herstart van de broker komt een wachtende reeks gepauzeerd terug.
/// </summary>
internal sealed partial class BeeldWachtrij : BackgroundService
{
    private const string Reeks = "Brug";
    private const int MaxStoringenAchtereen = 2;

    private readonly BeeldOpdrachtStore _store;
    private readonly BeeldService _service;
    private readonly AiSettingsStore _settings;
    private readonly RequestGate _gate;
    private readonly AiWachtrij _wachtrij;
    private readonly BeeldKaart _kaart;
    private readonly Voorrang _voorrang;
    private readonly ActivityLog _log;
    private readonly ComfyBeheer _comfy;
    private readonly ProviderStream _stream;
    private readonly TokenUsageStore _usage;

    private readonly Lock _slot = new();
    private readonly List<BeeldOpdrachtRegel> _lijst;
    private readonly Dictionary<string, TaskCompletionSource<BeeldOpdrachtRegel>> _wachters = [];
    private readonly SemaphoreSlim _sein = new(0, 1);

    private bool _gepauzeerd;
    private bool _pauzeNaHerstart;
    private bool _groeperen = true;
    private string? _geladen;
    private int _storingen;
    private Poging? _poging;

    /// <summary>De opdracht die nu aan de poort staat of gemaakt wordt.</summary>
    private sealed class Poging(BeeldOpdrachtRegel opdracht, CancellationTokenSource stop)
    {
        public BeeldOpdrachtRegel Opdracht { get; } = opdracht;
        public CancellationTokenSource Stop { get; } = stop;
        public long VraagId { get; set; }
        public bool Begonnen { get; set; }
        /// <summary>Iets anders gaat voor: deze beurt niet meer gebruiken.</summary>
        public bool Afgezien { get; set; }
        public bool StopGevraagd { get; set; }
    }

    public BeeldWachtrij(
        BeeldOpdrachtStore store,
        BeeldService service,
        AiSettingsStore settings,
        RequestGate gate,
        AiWachtrij wachtrij,
        BeeldKaart kaart,
        Voorrang voorrang,
        ComfyBeheer comfy,
        ProviderStream stream,
        TokenUsageStore usage,
        ActivityLog log)
    {
        (_store, _service, _settings, _gate, _wachtrij, _kaart, _voorrang, _log) =
            (store, service, settings, gate, wachtrij, kaart, voorrang, log);
        (_comfy, _stream, _usage) = (comfy, stream, usage);

        _lijst = store.Laad();
        foreach (var o in _lijst.Where(o => o.Status is BeeldOpdrachtRegel.Wachtend or BeeldOpdrachtRegel.Bezig).ToList())
        {
            if (o.Applicatie == Reeks)
            {
                o.Status = BeeldOpdrachtRegel.Wachtend;
                o.Melding = null;
                o.GestartOp = null;
                _gepauzeerd = _pauzeNaHerstart = true;
            }
            else
            {
                // Wie op dit beeld wachtte, is de verbinding met de herstart kwijtgeraakt.
                o.Status = BeeldOpdrachtRegel.Gestopt;
                o.Melding = "De broker is herstart.";
                o.KlaarOp = DateTimeOffset.Now;
            }

            store.Bewaar(o);
        }
    }

    // ---------------------------------------------------------------- beheren

    public BeeldWachtrijStand Stand()
    {
        var opVoorrang = _gate.WachtOpVoorrang();
        lock (_slot)
        {
            var lijst = _lijst.Select(o => new BeeldOpdrachtRegel
            {
                Id = o.Id,
                Soort = o.Soort,
                // De vraag aan het model hoeft niet bij elke peiling mee.
                Details = o.Details with { Berichten = null },
                Resultaat = o.Resultaat,
                Volgorde = o.Volgorde,
                Status = o.Status,
                Applicatie = o.Applicatie,
                Prompt = o.Prompt,
                Negatief = o.Negatief,
                Breedte = o.Breedte,
                Hoogte = o.Hoogte,
                Seed = o.Seed,
                Model = o.Model,
                Melding = o.Melding,
                Bestand = o.Bestand,
                Voortgang = o.Voortgang,
                GemaaktOp = o.GemaaktOp,
                GestartOp = o.GestartOp,
                KlaarOp = o.KlaarOp,
            }).ToList();

            if (_poging is { Begonnen: false } p && lijst.FirstOrDefault(o => o.Id == p.Opdracht.Id) is { } aanDePoort)
            {
                aanDePoort.Melding = opVoorrang.Contains(p.VraagId)
                    ? $"wacht: {_voorrang.Instelling.Applicatie} heeft voorrang"
                    : "wacht op de videokaart (zie Nu bezig)";
            }

            return new BeeldWachtrijStand(_gepauzeerd, lijst);
        }
    }

    /// <summary>Zet opdrachten achteraan in de rij.</summary>
    public void VoegToe(IEnumerable<BeeldOpdrachtRegel> nieuw)
    {
        lock (_slot)
        {
            var volgorde = _lijst.Count == 0 ? 0 : _lijst.Max(o => o.Volgorde);
            foreach (var o in nieuw)
            {
                if (_lijst.Any(bestaand => bestaand.Id == o.Id))
                {
                    continue; // dezelfde aanvraag twee keer
                }

                if (Taalwerk(o))
                {
                    o.Model = Taalkeuze(o.Details).Model;
                }

                o.Volgorde = ++volgorde;
                _lijst.Add(o);
                _store.Bewaar(o);
            }

            // Zoals de wachtrij van de Brug: na een herstart begint hij weer bij Hervat of bij een nieuwe opdracht.
            if (_pauzeNaHerstart)
            {
                _gepauzeerd = _pauzeNaHerstart = false;
            }
        }

        Herzie();
    }

    /// <summary>Wacht tot een opdracht klaar, mislukt of gestopt is. Ziet de aanvrager ervan af, dan stopt de opdracht.</summary>
    public async Task<BeeldOpdrachtRegel> WachtOpAsync(string id, CancellationToken ct)
    {
        Task<BeeldOpdrachtRegel> klaar;
        lock (_slot)
        {
            var o = _lijst.First(o => o.Id == id);
            if (o.Status is not (BeeldOpdrachtRegel.Wachtend or BeeldOpdrachtRegel.Bezig))
            {
                return o;
            }

            if (!_wachters.TryGetValue(id, out var wachter))
            {
                _wachters[id] = wachter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            klaar = wachter.Task;
        }

        try
        {
            return await klaar.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Afbreken(id, "De aanvrager is gestopt met wachten.");
            throw;
        }
    }

    public void Wijzig(string id, string? prompt, string? negatief, int? seed, string? model, BeeldDetails? details)
    {
        lock (_slot)
        {
            if (Zoek(id, BeeldOpdrachtRegel.Wachtend) is not { } o || _poging is { Begonnen: true } p && p.Opdracht == o)
            {
                return;
            }

            o.Prompt = string.IsNullOrWhiteSpace(prompt) ? o.Prompt : prompt.Trim();
            o.Negatief = negatief?.Trim() ?? o.Negatief;
            o.Seed = seed ?? o.Seed;
            o.Model = model ?? o.Model;
            o.Details = details ?? o.Details;
            if (Taalwerk(o))
            {
                o.Model = Taalkeuze(o.Details).Model;
            }

            _store.Bewaar(o);
        }

        Herzie();
    }

    /// <summary>Ziet van één opdracht af zonder de rij te pauzeren: lopend wordt hij gestopt, wachtend gaat hij uit de lijst.</summary>
    public void ZieAf(string id)
    {
        bool loopt;
        lock (_slot)
        {
            loopt = _poging is { Begonnen: true } p && p.Opdracht.Id == id;
        }

        if (loopt)
        {
            Afbreken(id, "Gestopt.");
        }
        else
        {
            Verwijder(id);
        }
    }

    /// <summary>Haalt een opdracht uit de lijst (het resultaat zelf blijft staan). Wat nu loopt blijft; stop dat eerst.</summary>
    public void Verwijder(string id)
    {
        lock (_slot)
        {
            if (_lijst.FirstOrDefault(o => o.Id == id) is not { } o || o.Status == BeeldOpdrachtRegel.Bezig)
            {
                return;
            }

            Haal(o);
        }

        Herzie();
    }

    /// <summary>Eén plek eerder (-1) of later (+1) tussen de wachtende opdrachten.</summary>
    public void Verplaats(string id, int richting)
    {
        lock (_slot)
        {
            var wachtend = _lijst.Where(o => o.Status == BeeldOpdrachtRegel.Wachtend).OrderBy(o => o.Volgorde).ToList();
            var van = wachtend.FindIndex(o => o.Id == id);
            var naar = van + Math.Sign(richting);
            if (van < 0 || naar < 0 || naar >= wachtend.Count || naar == van)
            {
                return;
            }

            (wachtend[van].Volgorde, wachtend[naar].Volgorde) = (wachtend[naar].Volgorde, wachtend[van].Volgorde);
            _store.Bewaar(wachtend[van]);
            _store.Bewaar(wachtend[naar]);
            _lijst.Sort((a, b) => a.Volgorde.CompareTo(b.Volgorde));
        }

        Herzie();
    }

    /// <summary>Een kopie met een nieuwe seed, direct onder het origineel.</summary>
    public void Dupliceer(string id)
    {
        lock (_slot)
        {
            var plek = _lijst.FindIndex(o => o.Id == id);
            if (plek < 0)
            {
                return;
            }

            var o = _lijst[plek];
            var kopie = new BeeldOpdrachtRegel
            {
                Volgorde = plek + 1 < _lijst.Count ? (o.Volgorde + _lijst[plek + 1].Volgorde) / 2 : o.Volgorde + 1,
                Prompt = o.Prompt,
                Negatief = o.Negatief,
                Breedte = o.Breedte,
                Hoogte = o.Hoogte,
                // Bij een beeld of video een nieuwe seed (dezelfde geeft hetzelfde resultaat).
                Seed = Taalwerk(o) ? null : Random.Shared.Next(0, int.MaxValue),
                Model = o.Model,
                Soort = o.Soort,
                Details = o.Details,
            };
            _lijst.Insert(plek + 1, kopie);
            _store.Bewaar(kopie);
        }

        Herzie();
    }

    public void Opnieuw(string id)
    {
        lock (_slot)
        {
            if (_lijst.FirstOrDefault(o => o.Id == id) is not { Status: BeeldOpdrachtRegel.Mislukt or BeeldOpdrachtRegel.Gestopt } o)
            {
                return;
            }

            o.Status = BeeldOpdrachtRegel.Wachtend;
            o.Melding = null;
            o.Bestand = null;
            o.Resultaat = null;
            o.Voortgang = 0;
            o.GestartOp = o.KlaarOp = null;
            _store.Bewaar(o);
        }

        Herzie();
    }

    /// <summary>Haalt alles weg dat klaar, mislukt of gestopt is; de resultaten zelf blijven staan.</summary>
    public void Wis()
    {
        lock (_slot)
        {
            foreach (var o in _lijst.Where(o => o.Status is not (BeeldOpdrachtRegel.Wachtend or BeeldOpdrachtRegel.Bezig)).ToList())
            {
                Haal(o);
            }
        }
    }

    public void Pauzeer()
    {
        lock (_slot)
        {
            _gepauzeerd = true;
            _pauzeNaHerstart = false;
        }

        Herzie();
    }

    public void Hervat()
    {
        lock (_slot)
        {
            _gepauzeerd = _pauzeNaHerstart = false;
            _storingen = 0;
        }

        Herzie();
    }

    /// <summary>Stopt de opdracht die nu loopt en pauzeert de reeks. Loopt er geen, dan alleen de pauze.</summary>
    public void StopHuidige()
    {
        string? id;
        lock (_slot)
        {
            id = _poging is { Begonnen: true } p ? p.Opdracht.Id : null;
        }

        Pauzeer();
        if (id is not null)
        {
            Afbreken(id, "Gestopt.");
        }
    }

    public void Instellen(bool? groeperen, int? ontlaadNa)
    {
        lock (_slot)
        {
            _groeperen = groeperen ?? _groeperen;
            _service.OntlaadNa = ontlaadNa ?? _service.OntlaadNa;
        }

        Herzie();
    }

    /// <summary>
    /// Er is iets veranderd (lijst, pauze of voorrang): staat er een andere opdracht aan de poort dan er nu gekozen zou
    /// worden, dan ziet de planner van die beurt af. En een slapende planner wordt gewekt.
    /// </summary>
    public void Herzie()
    {
        CancellationTokenSource? afzien = null;
        lock (_slot)
        {
            if (_poging is { Begonnen: false } p && Kies() != p.Opdracht)
            {
                p.Afgezien = true;
                afzien = p.Stop;
            }

            if (_sein.CurrentCount == 0)
            {
                _sein.Release();
            }
        }

        Annuleer(afzien);
    }

    private void Afbreken(string id, string reden)
    {
        CancellationTokenSource? stop = null;
        lock (_slot)
        {
            if (_poging is { Begonnen: true } p && p.Opdracht.Id == id)
            {
                p.StopGevraagd = true;
                stop = p.Stop;
            }
            else if (Zoek(id, BeeldOpdrachtRegel.Wachtend) is { } o)
            {
                Rond(o, BeeldOpdrachtRegel.Gestopt, reden);
            }
        }

        Annuleer(stop);
        Herzie();
    }

    private static void Annuleer(CancellationTokenSource? bron)
    {
        try
        {
            bron?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Net klaar.
        }
    }

    private BeeldOpdrachtRegel? Zoek(string id, string status) => _lijst.FirstOrDefault(o => o.Id == id && o.Status == status);

    private void Haal(BeeldOpdrachtRegel o)
    {
        if (_wachters.Remove(o.Id, out var wachter))
        {
            o.Status = o.Status == BeeldOpdrachtRegel.Wachtend ? BeeldOpdrachtRegel.Gestopt : o.Status;
            o.Melding ??= "Uit de wachtrij gehaald.";
            wachter.TrySetResult(o);
        }

        _lijst.Remove(o);
        _store.Verwijder(o.Id);
    }

    /// <summary>Zet de eindstand van een opdracht, bewaart hem en laat wie erop wacht het weten. Onder het slot.</summary>
    private void Rond(BeeldOpdrachtRegel o, string status, string? melding)
    {
        o.Status = status;
        o.Melding = melding;
        o.KlaarOp = DateTimeOffset.Now;
        _store.Bewaar(o);
        if (_wachters.Remove(o.Id, out var wachter))
        {
            wachter.TrySetResult(o);
        }
    }

    // ---------------------------------------------------------------- lopen

    /// <summary>De volgende opdracht, of null als er niets te doen is. Onder het slot.</summary>
    private BeeldOpdrachtRegel? Kies()
    {
        var voorrang = _voorrang.Instelling.Applicatie;
        (int, int) Laag(BeeldOpdrachtRegel o) =>
            (string.Equals(o.Applicatie, voorrang, StringComparison.OrdinalIgnoreCase) ? 0 : 1, o.Applicatie == Reeks ? 1 : 0);

        var rij = _lijst
            .Where(o => o.Status == BeeldOpdrachtRegel.Wachtend && (!_gepauzeerd || o.Applicatie != Reeks))
            .OrderBy(Laag)
            .ThenBy(o => o.Volgorde)
            .ToList();
        if (rij.Count == 0)
        {
            return null;
        }

        // Binnen de voorste laag: eerst wat voor het geladen model wacht, anders de voorste.
        var voorste = rij.TakeWhile(o => Laag(o) == Laag(rij[0])).ToList();
        var volgende = (_groeperen ? voorste.FirstOrDefault(o => Sleutel(o) == _geladen) : null) ?? voorste[0];

        // Moet daarvoor van model gewisseld worden, dan gaat een wachtende prompt eerst.
        return Sleutel(volgende) == _geladen
            ? volgende
            : voorste.FirstOrDefault(o => o.Soort == BeeldOpdrachtRegel.Schrijven) ?? volgende;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            Poging? poging = null;
            lock (_slot)
            {
                if (Kies() is { } volgende)
                {
                    poging = _poging = new Poging(volgende, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                }
            }

            try
            {
                if (poging is null)
                {
                    await _sein.WaitAsync(stoppingToken);
                    continue;
                }

                await VoerUitAsync(poging, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                lock (_slot)
                {
                    _poging = null;
                }

                poging?.Stop.Dispose();
            }
        }
    }

    private async Task VoerUitAsync(Poging poging, CancellationToken afsluiten)
    {
        var o = poging.Opdracht;
        var taal = Taalwerk(o);
        var keuze = taal ? Taalkeuze(o.Details) : (Provider: AiProvider.LmStudio, Url: _settings.Current.LmStudio.Url, Model: "");
        if (taal)
        {
            o.Model = keuze.Model;
        }

        var vraag = _wachtrij.Aanmelden(
            taal ? Taalapplicatie(o) : o.Applicatie,
            o.Details.Onderdeel ?? (o.Soort == BeeldOpdrachtRegel.Video ? "Video" : o.Applicatie == Reeks ? "Nieuw beeld" : "Tekenen"),
            o.Model.Length > 0 ? o.Model : "beeldmodel",
            taal ? "chat" : o.Soort,
            poging.Stop.Token);
        lock (_slot)
        {
            poging.VraagId = vraag.Id;
        }

        var heeftService = false;
        var storing = false;
        string? fout = "Afgebroken.";

        // Vanaf hier is de opdracht bezig en telt hij niet meer als "aan de poort".
        void Begin()
        {
            lock (_slot)
            {
                if (poging.Afgezien || poging.Begonnen)
                {
                    return;
                }

                poging.Begonnen = true;
                o.Status = BeeldOpdrachtRegel.Bezig;
                o.Melding = "Videogeheugen vrijmaken…";
                o.Voortgang = 0;
                o.GestartOp = DateTimeOffset.Now;
                o.KlaarOp = null;
                _store.Bewaar(o);
            }

            _wachtrij.Begonnen(vraag);
        }

        async Task<int> WerkAsync()
        {
            if (poging.Afgezien)
            {
                throw new OperationCanceledException();
            }

            var melding = o.Soort switch
            {
                BeeldOpdrachtRegel.Video => await VideoAsync(o, vraag),
                BeeldOpdrachtRegel.Schrijven or BeeldOpdrachtRegel.Tekst => await TaalAsync(o, vraag, keuze),
                _ => await BeeldAsync(o, vraag),
            };

            lock (_slot)
            {
                o.Voortgang = 1;
                _geladen = Sleutel(o);
                _storingen = 0;
                Rond(o, BeeldOpdrachtRegel.Klaar, melding);
            }

            return 0;
        }

        try
        {
            if (o.Soort == BeeldOpdrachtRegel.Video && o.Details.Bron is { Length: > 0 } && _comfy.WerkplaatsOpen)
            {
                // De werkplaats houdt de beurt al vast: aan de poort zou de video wachten tot die dichtgaat.
                Begin();
                await WerkAsync();
            }
            else
            {
                await _gate.RunGatedAsync(
                    keuze.Provider,
                    keuze.Url,
                    taal && keuze.Model.Length > 0 ? keuze.Model : null, // beeld en video: de kaart voor zich alleen
                    new Aanvrager(vraag.Applicatie, vraag.Id, taal ? null : _kaart.Service),
                    WerkAsync,
                    vraag.Token,
                    () =>
                    {
                        heeftService = !taal;
                        Begin();
                    });
            }

            fout = null;
            _log.Add("broker", $"{Naam(o)} klaar voor {o.Applicatie}: {o.Bestand ?? o.Model}");
        }
        catch (OperationCanceledException) when (AiWachtrij.IsGeannuleerd(vraag) || poging.StopGevraagd)
        {
            fout = "Geannuleerd.";
            lock (_slot)
            {
                Rond(o, BeeldOpdrachtRegel.Gestopt, "Gestopt.");
            }
        }
        catch (OperationCanceledException) when (poging.Afgezien || afsluiten.IsCancellationRequested)
        {
            // Van de beurt afgezien (iets anders gaat voor) of de broker sluit af: hij blijft wachten.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            fout = ex.Message;
            storing = ex is not BeeldOpdrachtMislukt;
            lock (_slot)
            {
                Rond(o, BeeldOpdrachtRegel.Mislukt, ex.Message);
                if (storing)
                {
                    _geladen = null;
                    // Eén storing houdt de reeks niet tegen; twee achter elkaar duidt op iets dat blijft.
                    if (++_storingen >= MaxStoringenAchtereen)
                    {
                        _gepauzeerd = true;
                    }
                }
            }

            _log.Add("broker", $"{Naam(o)} mislukt: {ex.Message}");
        }
        finally
        {
            if (heeftService)
            {
                _kaart.Service.Release();
            }

            if (poging.Begonnen || AiWachtrij.IsGeannuleerd(vraag))
            {
                _wachtrij.Afronden(vraag, fout);
            }
            else
            {
                _wachtrij.Vergeet(vraag);
            }
        }

        if (storing)
        {
            // Even de tijd om werkgeheugen vrij te geven voordat de volgende de service opnieuw start.
            await Task.Delay(TimeSpan.FromSeconds(5), afsluiten);
        }
    }

    private static string Naam(BeeldOpdrachtRegel o) => o.Soort switch
    {
        BeeldOpdrachtRegel.Video => "Video",
        BeeldOpdrachtRegel.Schrijven => "Prompt",
        BeeldOpdrachtRegel.Tekst => "Beschrijving",
        _ => "Beeld",
    };
}
