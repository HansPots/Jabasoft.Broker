using System.Text.Json;

namespace Jabasoft.Broker;

/// <summary>Wat de gebruiker instelt: welke applicatie voorrang heeft (null = geen) en hoe lang de broker na haar laatste vraag op haar wacht.</summary>
internal sealed record VoorrangInstelling(string? Applicatie = null, int WachtMinuten = Voorrang.StandaardMinuten);

/// <summary>
/// Wie een beurt op de videokaart vraagt (zie <see cref="RequestGate"/>).
/// </summary>
/// <param name="Applicatie">Zoals in de wachtrij staat; bepaalt of de vraag voorrang heeft.</param>
/// <param name="Id">Het nummer in <see cref="AiWachtrij"/>, om in Nu bezig te kunnen zeggen waarom iets wacht.</param>
/// <param name="Middel">Wat naast de beurt ook vrij moet zijn (de beeldservice). De poort neemt het samen met de beurt; de aanroeper geeft het terug.</param>
/// <param name="Klein">Een klein model dat naast het geladen model past (embedding): hoeft niet op de applicatie met voorrang te wachten.</param>
/// <param name="NietUitstellen">Werk dat de kaart al gebruikt (ComfyUI buiten de broker om): alleen nog vastleggen, nooit laten wachten.</param>
internal sealed record Aanvrager(string Applicatie, long Id = 0, SemaphoreSlim? Middel = null, bool Klein = false, bool NietUitstellen = false);

/// <summary>
/// Voorrang voor één applicatie. Twee dingen:
/// <list type="bullet">
/// <item>Staat de applicatie met voorrang te wachten, dan begint er niets anders.</item>
/// <item>Na haar laatste vraag wacht de broker nog even: zolang begint er niets dat haar model uit het geheugen zou
/// halen. Hetzelfde taalmodel en kleine modellen mogen wel.</item>
/// </list>
/// Wat loopt wordt nooit afgebroken. De instelling staat in %PROGRAMDATA%\Jabasoft\voorrang.json, naast ai.json.
/// </summary>
internal sealed class Voorrang
{
    public const int StandaardMinuten = 5;
    public const int MaxMinuten = 60;

    /// <summary>De applicaties die voorrang kunnen krijgen.</summary>
    public static readonly string[] Keuzes = ["Brug", "Hermes", "Claude"];

    public static string StandaardPad => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Jabasoft", "voorrang.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Lock _slot = new();
    private readonly string? _pad;
    private readonly Func<DateTimeOffset> _nu;

    /// <summary>Per applicatie: hoeveel er loopt, wanneer het laatste klaar was en met welk taalmodel (null = beeld of video).</summary>
    private readonly Dictionary<string, Gebruik> _gebruik = new(StringComparer.OrdinalIgnoreCase);

    private VoorrangInstelling _instelling;

    private sealed class Gebruik
    {
        public int Lopend;
        public DateTimeOffset? Laatst;
        public string? Model;
    }

    /// <param name="pad">Waar de instelling bewaard wordt; null = alleen in het geheugen (proeven).</param>
    /// <param name="nu">De klok; alleen voor proeven anders dan nu.</param>
    public Voorrang(string? pad = null, Func<DateTimeOffset>? nu = null)
    {
        _pad = pad;
        _nu = nu ?? (() => DateTimeOffset.Now);
        _instelling = Lees();
    }

    public VoorrangInstelling Instelling
    {
        get
        {
            lock (_slot)
            {
                return _instelling;
            }
        }
    }

    /// <summary>De modules van de Brug vragen onder hun eigen naam, maar tellen voor de voorrang samen als "Brug".</summary>
    public static string Groep(string applicatie) => applicatie is "ImageFunn" or "AI Studio" or "TabStudio" or "Proefbank" ? "Brug" : applicatie;

    public VoorrangInstelling Bewaar(VoorrangInstelling nieuw)
    {
        var schoon = Schoon(nieuw);
        lock (_slot)
        {
            _instelling = schoon;
            if (_pad is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_pad)!);
                    File.WriteAllText(_pad, JsonSerializer.Serialize(schoon, Json));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Niet kunnen bewaren breekt niets: de keuze geldt dan tot de broker stopt.
                }
            }

            return schoon;
        }
    }

    public bool Heeft(string applicatie) =>
        Instelling.Applicatie is { } gekozen && string.Equals(Groep(applicatie), gekozen, StringComparison.OrdinalIgnoreCase);

    public void Begonnen(string applicatie, string? model)
    {
        lock (_slot)
        {
            var gebruik = Van(applicatie);
            gebruik.Lopend++;
            gebruik.Model = model;
        }
    }

    public void Klaar(string applicatie)
    {
        lock (_slot)
        {
            var gebruik = Van(applicatie);
            gebruik.Lopend = Math.Max(0, gebruik.Lopend - 1);
            gebruik.Laatst = _nu();
        }
    }

    /// <summary>Tot wanneer de broker op de applicatie met voorrang wacht; null als hij niet wacht.</summary>
    public DateTimeOffset? HoudtVastTot()
    {
        lock (_slot)
        {
            return Houdt()?.Tot;
        }
    }

    /// <summary>
    /// Moet werk van een ANDERE applicatie nog wachten omdat die met voorrang net bezig was? <paramref name="model"/>
    /// is het taalmodel van dat werk, null voor beeld en video (die halen alles uit het geheugen).
    /// </summary>
    public bool Uitstellen(string? model, bool klein)
    {
        if (klein)
        {
            return false;
        }

        lock (_slot)
        {
            return Houdt() is { } vast && (model is null || !string.Equals(model, vast.Model, StringComparison.OrdinalIgnoreCase));
        }
    }

    private (DateTimeOffset Tot, string? Model)? Houdt()
    {
        if (_instelling.Applicatie is not { } gekozen ||
            !_gebruik.TryGetValue(gekozen, out var gebruik) ||
            gebruik.Lopend > 0 ||
            gebruik.Laatst is not { } laatst)
        {
            return null;
        }

        var tot = laatst + TimeSpan.FromMinutes(_instelling.WachtMinuten);
        return tot > _nu() ? (tot, gebruik.Model) : null;
    }

    private Gebruik Van(string applicatie)
    {
        var groep = Groep(applicatie);
        if (!_gebruik.TryGetValue(groep, out var gebruik))
        {
            _gebruik[groep] = gebruik = new Gebruik();
        }

        return gebruik;
    }

    private static VoorrangInstelling Schoon(VoorrangInstelling instelling) => new(
        Keuzes.FirstOrDefault(k => string.Equals(k, instelling.Applicatie?.Trim(), StringComparison.OrdinalIgnoreCase)),
        Math.Clamp(instelling.WachtMinuten, 0, MaxMinuten));

    private VoorrangInstelling Lees()
    {
        try
        {
            return _pad is not null && File.Exists(_pad) && JsonSerializer.Deserialize<VoorrangInstelling>(File.ReadAllText(_pad)) is { } bewaard
                ? Schoon(bewaard)
                : new VoorrangInstelling();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new VoorrangInstelling();
        }
    }
}
