using Jabasoft.Base.AiBroker;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// Hoe de beeldwachtrij ervoor staat: gepauzeerd of niet, en alle opdrachten op volgorde. <paramref name="Gemengd"/>
/// zegt dat deze broker ook video's, prompts en beschrijvingen aanneemt: een oudere zou die als beeld tekenen.
/// </summary>
internal sealed record BeeldWachtrijStand(bool Gepauzeerd, IReadOnlyList<BeeldOpdrachtRegel> Opdrachten, bool Gemengd = true, bool Film = true);

/// <summary>De stand van één opdracht; <paramref name="Resultaat"/> is bij een service-opdracht het antwoord van de beeldservice.</summary>
internal sealed record BeeldOpdrachtStand(string Status, string? Melding, double Voortgang, string? JobId, string? Bestand, string? Resultaat);

/// <summary>
/// De beeldwachtrij van de broker: beelden, video's, films, prompts en beschrijvingen van de Brug, Hermes en Claude in
/// één rij, die ook doorloopt als de Brug dicht is. Wat elke soort doet staat in BeeldWachtrij.Soorten.cs en
/// BeeldWachtrij.Film.cs. De planner kiest telkens de volgende opdracht:
/// <list type="number">
/// <item>van de applicatie met voorrang;</item>
/// <item>waar iemand op zit te wachten (een knop in de Brug, en alles wat niet de reeks van de Brug is);</item>
/// <item>voor het model dat al geladen is (als "per model groeperen" aan staat);</item>
/// <item>moet er toch van model gewisseld worden, dan eerst een wachtende prompt;</item>
/// <item>op volgorde van de lijst.</item>
/// </list>
/// De gekozen opdracht vraagt de beurt op de videokaart (<see cref="RequestGate"/>) en staat dan in Nu bezig. Komt er
/// intussen iets binnen dat voor moet, dan ziet hij van die beurt af en kiest opnieuw.
/// Na een herstart van de broker komt een wachtende reeks gepauzeerd terug. Een knop in de Brug ("direct") loopt ook
/// als de reeks stilstaat, en vervalt als niemand er meer naar vraagt terwijl hij nog wacht.
/// </summary>
internal sealed partial class BeeldWachtrij : BackgroundService
{
    private const string Reeks = "Brug";
    private const int MaxStoringenAchtereen = 2;
    private static readonly TimeSpan MaxStilte = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BewaarDirect = TimeSpan.FromHours(1);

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
    /// <summary>Wanneer de Brug voor het laatst naar een directe opdracht vroeg.</summary>
    private readonly Dictionary<string, DateTimeOffset> _gevraagd = [];
    private readonly SemaphoreSlim _sein = new(0, 1);

    private bool _gepauzeerd;
    private bool _pauzeNaHerstart;
    private bool _groeperen = true;
    private string? _geladen;
    private int _storingen;
    private Poging? _poging;

    /// <summary>De opdracht waarvoor "Neem nu" gekozen is.</summary>
    private string? _neemNu;

    // Voor de poort, die het slot van de rij niet mag nemen: bijgewerkt door Momentopname.
    private volatile bool _neemNuOpen;
    private long _afTeMakenSinds = long.MaxValue;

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
        /// <summary>De kaart is terug en het vervolg loopt: de rij begint intussen niets.</summary>
        public bool InVervolg { get; set; }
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
        _gate.BeeldNeemNu = () => _neemNuOpen;
        _gate.BeeldAfTeMaken = grens => Interlocked.Read(ref _afTeMakenSinds) < grens.UtcTicks;

        _lijst = store.Laad();
        foreach (var o in _lijst.Where(o => o.Status is BeeldOpdrachtRegel.Wachtend or BeeldOpdrachtRegel.Bezig).ToList())
        {
            if (o.Applicatie == Reeks && !o.Details.Direct)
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
            var beurten = Verwachting();
            // Een afgehandelde directe opdracht staat niet meer in de lijst: het scherm dat erom vroeg toont het resultaat.
            var lijst = _lijst.Where(o => !o.Details.Direct || Loopt(o)).Select(o => new BeeldOpdrachtRegel
            {
                Id = o.Id,
                Soort = o.Soort,
                // De vraag aan het model en de opdracht voor de service hoeven niet bij elke peiling mee.
                Details = o.Details with { Berichten = null, Opdracht = null },
                Resultaat = Taalwerk(o) ? o.Resultaat : null,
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
                Beurt = beurten.IndexOf(o) is >= 0 and var beurt ? beurt + 1 : null,
                Laag = Laag(o) is var (werkplaats, voorrang, reeks) ? werkplaats * 4 + voorrang * 2 + reeks : 0,
                NeemNu = o.Id == _neemNu,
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

    /// <summary>
    /// De stand van één opdracht, voor het scherm dat erop wacht. Vragen houdt een wachtende directe opdracht in leven.
    /// Null = de broker kent hem niet (meer).
    /// </summary>
    public BeeldOpdrachtStand? Stand(string id)
    {
        var opVoorrang = _gate.WachtOpVoorrang();
        lock (_slot)
        {
            if (_lijst.FirstOrDefault(o => o.Id == id) is not { } o)
            {
                return null;
            }

            _gevraagd[id] = DateTimeOffset.Now;
            var melding = o.Melding;
            if (o.Status == BeeldOpdrachtRegel.Wachtend)
            {
                melding = _poging is { Begonnen: false } p && p.Opdracht == o
                    ? opVoorrang.Contains(p.VraagId)
                        ? $"Wacht: {_voorrang.Instelling.Applicatie} heeft voorrang…"
                        : "Wacht op de videokaart (zie Nu bezig)…"
                    : "Wacht op de wachtrij (zie ImageFunn › Wachtrij)…";
            }

            return new BeeldOpdrachtStand(o.Status, melding, o.Voortgang, o.JobId, o.Bestand, o.Resultaat);
        }
    }

    private static bool Loopt(BeeldOpdrachtRegel o) => o.Status is BeeldOpdrachtRegel.Wachtend or BeeldOpdrachtRegel.Bezig;

    /// <summary>Zet opdrachten achteraan in de rij.</summary>
    public void VoegToe(IEnumerable<BeeldOpdrachtRegel> nieuw)
    {
        lock (_slot)
        {
            var oud = DateTimeOffset.Now - BewaarDirect;
            foreach (var klaar in _lijst.Where(o => o.Details.Direct && !Loopt(o) && o.KlaarOp < oud).ToList())
            {
                Haal(klaar);
            }

            var volgorde = _lijst.Count == 0 ? 0 : _lijst.Max(o => o.Volgorde);
            var reeks = false;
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

                if (o.Details.Direct)
                {
                    _gevraagd[o.Id] = DateTimeOffset.Now;
                }
                else
                {
                    reeks = true;
                }

                o.Volgorde = ++volgorde;
                _lijst.Add(o);
                _store.Bewaar(o);
            }

            // Zoals de wachtrij van de Brug: na een herstart begint hij weer bij Hervat of bij een nieuwe opdracht.
            if (_pauzeNaHerstart && reeks)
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
            // Een directe opdracht blijft als "gestopt" bekend, zodat het scherm dat weet.
            loopt = _poging is { Begonnen: true } p && p.Opdracht.Id == id
                    || _lijst.Any(o => o.Id == id && o.Details.Direct && Loopt(o));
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
                Seed = o.Soort is BeeldOpdrachtRegel.Beeld or BeeldOpdrachtRegel.Video ? Random.Shared.Next(0, int.MaxValue) : null,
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

            Momentopname();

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

    /// <summary>
    /// "Neem nu": deze opdracht is de eerstvolgende na wat er loopt, ook als daarvoor van model gewisseld wordt, de reeks
    /// stilstaat of een ander voorrang heeft. Er is er één tegelijk; de laatste keuze geldt.
    /// </summary>
    public void NeemNu(string id)
    {
        long? aanDePoort = null;
        lock (_slot)
        {
            if (Zoek(id, BeeldOpdrachtRegel.Wachtend) is null)
            {
                return;
            }

            _neemNu = id;
            if (_poging is { Begonnen: false } p && p.Opdracht.Id == id)
            {
                aanDePoort = p.VraagId;
            }
        }

        if (aanDePoort is { } nummer)
        {
            _gate.NeemNu(nummer);
        }

        Herzie();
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
        _gevraagd.Remove(o.Id);
        if (_neemNu == o.Id)
        {
            _neemNu = null;
        }
        _store.Verwijder(o.Id);
    }

    /// <summary>Zet de eindstand van een opdracht, bewaart hem en laat wie erop wacht het weten. Onder het slot.</summary>
    private void Rond(BeeldOpdrachtRegel o, string status, string? melding)
    {
        o.Status = status;
        o.Melding = melding;
        o.KlaarOp = DateTimeOffset.Now;
        _store.Bewaar(o);
        if (_neemNu == o.Id)
        {
            _neemNu = null;
        }

        if (_wachters.Remove(o.Id, out var wachter))
        {
            wachter.TrySetResult(o);
        }
    }

    // ---------------------------------------------------------------- lopen

    /// <summary>De volgende opdracht, of null als er niets te doen is. Onder het slot.</summary>
    private BeeldOpdrachtRegel? Kies()
    {
        if (_neemNu is not null && Zoek(_neemNu, BeeldOpdrachtRegel.Wachtend) is { } nu)
        {
            return nu;
        }

        var rij = OpVolgorde(_lijst.Where(o => o.Status == BeeldOpdrachtRegel.Wachtend && (!_gepauzeerd || o.Applicatie != Reeks || o.Details.Direct)));
        return rij.Count == 0 ? null : Kies(rij, Geladen(), _groeperen || _gate.VoorrangWacht());
    }

    private List<BeeldOpdrachtRegel> OpVolgorde(IEnumerable<BeeldOpdrachtRegel> wachtend) =>
        wachtend.OrderBy(Laag).ThenBy(o => o.Volgorde).ToList();

    private (int, int, int) Laag(BeeldOpdrachtRegel o) =>
        // Staat de werkplaats open, dan eerst wat daarin kan: de rest wacht aan de poort tot hij dichtgaat.
        (_comfy.WerkplaatsOpen && KanZonderBeurt(o) ? 0 : 1,
            _voorrang.Heeft(o.Applicatie, Deel(o)) ? 0 : 1,
            o.Applicatie == Reeks && !o.Details.Direct ? 1 : 0);

    /// <summary>Het model dat nog geladen is; een beeldmodel is weg zodra er een taalvraag geweest is.</summary>
    private string? Geladen() =>
        _gate.BeeldGeladen || _geladen?.StartsWith("tekst:", StringComparison.Ordinal) == true ? _geladen : null;

    /// <summary>De keuze uit een niet lege rij die al op volgorde staat.</summary>
    private BeeldOpdrachtRegel Kies(List<BeeldOpdrachtRegel> rij, string? geladen, bool groeperen)
    {
        // Binnen de voorste laag: eerst wat voor het geladen model wacht, anders de voorste.
        var voorste = rij.TakeWhile(o => Laag(o) == Laag(rij[0])).ToList();
        var volgende = (groeperen ? voorste.FirstOrDefault(o => Sleutel(o) == geladen) : null) ?? voorste[0];
        if (Sleutel(volgende) == geladen)
        {
            return volgende;
        }

        // Moet daarvoor van model gewisseld worden, dan gaat een wachtende prompt eerst.
        volgende = voorste.FirstOrDefault(o => o.Soort == BeeldOpdrachtRegel.Schrijven) ?? volgende;

        // Wisselt de voorrang van model, dan eerst wat voor het geladen model al klaarstond. Films hoeven niet eerst af.
        return _voorrang.Heeft(volgende.Applicatie, Deel(volgende)) && Sleutel(volgende) != geladen
            ? rij.FirstOrDefault(o => o.Soort != BeeldOpdrachtRegel.Film && Sleutel(o) == geladen && o.GemaaktOp < volgende.GemaaktOp) ?? volgende
            : volgende;
    }

    /// <summary>In welke volgorde de wachtende opdrachten naar verwachting aan de beurt komen. Onder het slot.</summary>
    private List<BeeldOpdrachtRegel> Verwachting()
    {
        var rest = OpVolgorde(_lijst.Where(o => o.Status == BeeldOpdrachtRegel.Wachtend));
        var geladen = _poging is { Begonnen: true } p && p.Opdracht.Status == BeeldOpdrachtRegel.Bezig ? Sleutel(p.Opdracht) : Geladen();
        var groeperen = _groeperen || _gate.VoorrangWacht();
        var uit = new List<BeeldOpdrachtRegel>(rest.Count);
        while (rest.Count > 0)
        {
            var volgende = rest.FirstOrDefault(o => o.Id == _neemNu) ?? Kies(rest, geladen, groeperen);
            uit.Add(volgende);
            rest.Remove(volgende);
            geladen = Sleutel(volgende);
        }

        return uit;
    }

    /// <summary>Werkt bij wat de poort van de rij moet weten. Onder het slot.</summary>
    private void Momentopname()
    {
        // Loopt er een vervolg, of houdt een ander de beeldservice vast, dan begint de rij niets: niet reserveren.
        var kan = _poging is not { InVervolg: true } && (_poging is { Begonnen: true } || _kaart.Service.CurrentCount > 0);
        _neemNuOpen = kan && _neemNu is not null && Zoek(_neemNu, BeeldOpdrachtRegel.Wachtend) is not null;

        var volgende = _poging is { Begonnen: false, Afgezien: false } p ? p.Opdracht : Kies();
        var afmaken = _poging is not { InVervolg: true } && volgende is { Status: BeeldOpdrachtRegel.Wachtend } &&
                      volgende.Soort != BeeldOpdrachtRegel.Film && Sleutel(volgende) == _geladen;
        Interlocked.Exchange(ref _afTeMakenSinds, afmaken ? volgende!.GemaaktOp.UtcTicks : long.MaxValue);
    }

    /// <summary>Het onderdeel van Jabasoft, voor voorrang per onderdeel.</summary>
    private static string? Deel(BeeldOpdrachtRegel o) => Voorrang.Groep(o.Applicatie) != "Brug" ? null : o.Soort switch
    {
        BeeldOpdrachtRegel.Film => "Film",
        BeeldOpdrachtRegel.Video => "Video",
        BeeldOpdrachtRegel.Comfy when o.Details.Werkstroom.Contains("i2v") || o.Details.Werkstroom.Contains("t2v") => "Video",
        _ => Voorrang.DeelVan("ImageFunn", o.Details.Onderdeel),
    };
    /// <summary>Video en losse werkstromen kunnen in een open werkplaats van ComfyUI draaien, zonder eigen beurt.</summary>
    private static bool KanZonderBeurt(BeeldOpdrachtRegel o) =>
        o.Soort == BeeldOpdrachtRegel.Comfy || o.Soort == BeeldOpdrachtRegel.Video && o.Details.Bron is { Length: > 0 };

    /// <summary>Laat wachtende directe opdrachten vervallen waar niemand meer naar vraagt (de Brug is gesloten).</summary>
    private async Task BewaakAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            List<string> verlaten;
            lock (_slot)
            {
                var grens = DateTimeOffset.Now - MaxStilte;
                verlaten = _lijst
                    .Where(o => o.Details.Direct && o.Status == BeeldOpdrachtRegel.Wachtend
                                && (_poging is not { Begonnen: true } p || p.Opdracht != o)
                                && (!_gevraagd.TryGetValue(o.Id, out var laatst) || laatst < grens))
                    .Select(o => o.Id)
                    .ToList();
            }

            foreach (var id in verlaten)
            {
                _log.Add("broker", "Wachtende opdracht vervallen: de aanvrager vraagt er niet meer naar");
                Afbreken(id, "Niemand wachtte er meer op.");
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _ = BewaakAsync(stoppingToken);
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
                    Momentopname();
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
            o.Model.Length > 0 ? o.Model : o.Soort == BeeldOpdrachtRegel.Comfy ? o.Details.Werkstroom : "beeldmodel",
            taal ? "chat" : o.Soort is BeeldOpdrachtRegel.Video or BeeldOpdrachtRegel.Comfy ? "video" : "beeld",
            poging.Stop.Token);
        lock (_slot)
        {
            poging.VraagId = vraag.Id;
        }

        var heeftService = false;
        var storing = false;
        var afgerond = false;
        Vervolg? vervolg = null;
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
                if (_neemNu == o.Id)
                {
                    _neemNu = null;
                }

                Momentopname();
            }

            _wachtrij.Begonnen(vraag);
        }

        void Gelukt(string? melding)
        {
            lock (_slot)
            {
                o.Voortgang = 1;
                _geladen = Sleutel(o);
                _storingen = 0;
                Rond(o, BeeldOpdrachtRegel.Klaar, melding);
                // Vóór de beurt teruggaat: de poort moet meteen weten wat de rij hierna wil.
                Momentopname();
            }
        }

        async Task<int> WerkAsync()
        {
            if (poging.Afgezien)
            {
                throw new OperationCanceledException();
            }

            string? melding = null;
            switch (o.Soort)
            {
                case BeeldOpdrachtRegel.Video:
                    melding = await VideoAsync(o, vraag);
                    break;
                case BeeldOpdrachtRegel.Comfy:
                    melding = await ComfyOpdrachtAsync(o, vraag);
                    break;
                case BeeldOpdrachtRegel.Schrijven or BeeldOpdrachtRegel.Tekst:
                    melding = await TaalAsync(o, vraag, keuze);
                    break;
                case BeeldOpdrachtRegel.Service:
                    (melding, vervolg) = await ServiceAsync(o, vraag);
                    break;
                case BeeldOpdrachtRegel.Film:
                    (melding, vervolg) = await FilmAsync(o, vraag);
                    break;
                default:
                    melding = await BeeldAsync(o, vraag);
                    break;
            }

            // Met een vervolg is hij nog niet klaar: dat loopt na de beurt.
            if (vervolg is null)
            {
                Gelukt(melding);
            }

            return 0;
        }

        try
        {
            if (KanZonderBeurt(o) && _comfy.WerkplaatsOpen)
            {
                // De werkplaats houdt de beurt al vast: aan de poort zou dit wachten tot die dichtgaat.
                Begin();
                await WerkAsync();
            }
            else
            {
                await _gate.RunGatedAsync(
                    keuze.Provider,
                    keuze.Url,
                    taal && keuze.Model.Length > 0 ? keuze.Model : null, // beeld en video: de kaart voor zich alleen
                    new Aanvrager(vraag.Applicatie, vraag.Id, taal ? null : _kaart.Service)
                    {
                        Deel = Deel(o),
                        NeemNu = o.Id == _neemNu,
                        Afmaken = !taal && o.Soort != BeeldOpdrachtRegel.Film && Sleutel(o) == _geladen,
                        Sinds = o.GemaaktOp,
                    },
                    WerkAsync,
                    vraag.Token,
                    () =>
                    {
                        heeftService = !taal;
                        Begin();
                    });
            }

            if (vervolg is not null)
            {
                // De kaart is terug (de service gaat via ComfyUI verder): uit Nu bezig, maar de service is nog bezet.
                _wachtrij.Afronden(vraag, null);
                afgerond = true;
                lock (_slot)
                {
                    poging.InVervolg = true;
                    Momentopname();
                }

                Gelukt(await vervolg(poging.Stop.Token));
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

            if (afgerond)
            {
                // Al uit Nu bezig.
            }
            else if (poging.Begonnen || AiWachtrij.IsGeannuleerd(vraag))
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
        BeeldOpdrachtRegel.Film => "Film",
        BeeldOpdrachtRegel.Comfy => "ComfyUI",
        _ => "Beeld",
    };
}
