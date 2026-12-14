using System.Text.Json;
using System.Text.Json.Serialization;
using Jabasoft.Base.AiBroker;

namespace Jabasoft.Broker;

/// <summary>
/// De ene AI-instelling van deze machine, bewaard door de broker.
///
/// Waarom hier en niet in elke app apart: de broker is de gedeelde
/// voorziening waar alle applicaties langs gaan. Zet je het model hier om,
/// dan werkt elke app er meteen mee - er valt niets te synchroniseren,
/// want er is maar een plek waar het staat.
///
/// Het bestand staat in %PROGRAMDATA%\Jabasoft\ai.json en niet in de
/// persoonlijke map van een gebruiker: de instelling geldt voor de hele
/// machine. Ook niet naast de exe van de broker - die map wordt bij elke
/// schone build leeggehaald.
///
/// Lukt schrijven niet (geen rechten), dan blijft de waarde wel in het
/// geheugen staan tot de broker stopt; de aanroeper krijgt terug wat er nu
/// geldt. Een instelling niet kunnen wegschrijven mag de broker niet
/// omleggen.
/// </summary>
public sealed class AiSettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly Lock _slot = new();
    private AiSettings _current;

    public AiSettingsStore()
    {
        _path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Jabasoft",
            "ai.json");

        _current = Lees();
    }

    /// <summary>Wat er nu ingesteld staat.</summary>
    public AiSettings Current
    {
        get
        {
            lock (_slot)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// De ingestelde maximale denktijd (seconden) voor dit model bij deze
    /// serversoort, of 0 als er geen apart limiet staat - zie
    /// AiServerSettings.DenktijdVoor. Gebruikt door de /api/chat/stream-
    /// route om een model dat te lang hardop denkt af te breken.
    /// </summary>
    public int MaxDenktijd(AiProvider provider, string model) =>
        (provider == AiProvider.Ollama ? Current.Ollama : Current.LmStudio).DenktijdVoor(model);

    /// <summary>
    /// Slaat een nieuwe instelling op en geeft terug wat er daadwerkelijk
    /// is neergezet - dat kan afwijken van wat er binnenkwam, want lege
    /// adressen worden vervangen door de standaardpoort van die soort.
    /// </summary>
    public AiSettings Save(AiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_slot)
        {
            // Een app die het zoekveld nog niet kent (oud gebouwd) stuurt null mee: dan blijft staan wat er stond,
            // in plaats van dat het zoeken stilletjes met de chatserver meewisselt.
            var schoon = Normaliseer(settings with { ZoekProvider = settings.ZoekProvider ?? _current.ZoekSoort });

            _current = schoon;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(schoon, Options));
            }
            catch (Exception)
            {
                // Zie de toelichting op deze klasse: niet kunnen bewaren mag
                // niets breken. De waarde geldt dan tot de broker stopt.
            }

            return schoon;
        }
    }

    /// <summary>Lege of rommelige adressen terug naar de standaardpoort, spaties eraf, de ondergrens binnen 0-1, het aantal contextronden binnen 0-5, en de wachttijd binnen 1-60 minuten.</summary>
    private static AiSettings Normaliseer(AiSettings settings) => settings with
    {
        LmStudio = Normaliseer(settings.LmStudio, AiSettings.DefaultLmStudioUrl),
        Ollama = Normaliseer(settings.Ollama, AiSettings.DefaultOllamaUrl),
        MinimumSemanticScore = Math.Clamp(settings.MinimumSemanticScore, 0, 1),
        MaxContextRondes = Math.Clamp(settings.MaxContextRondes, 0, 5),
        ChatTimeoutSeconden = Math.Clamp(settings.ChatTimeoutSeconden, 60, 3600),
        // Vastzetten: een instelling van vóór de splitsing zoekt op de soort die toen gekozen was.
        ZoekProvider = settings.ZoekProvider ?? settings.Provider,
    };

    /// <summary>
    /// Ook bestand tegen een ontbrekend blok: een instellingenbestand van
    /// voor de splitsing per serversoort heeft er geen, en dan is null hier
    /// het eerste wat binnenkomt.
    /// </summary>
    private static AiServerSettings Normaliseer(AiServerSettings? server, string standaardUrl)
    {
        if (server is null)
        {
            return new AiServerSettings(standaardUrl, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var url = server.Url?.Trim();

        return server with
        {
            Url = string.IsNullOrWhiteSpace(url) ? standaardUrl : url,
            ChatModel = server.ChatModel?.Trim() ?? string.Empty,
            EmbedModel = server.EmbedModel?.Trim() ?? string.Empty,
            CodeModel = server.CodeModel?.Trim() ?? string.Empty,
            ControleModel = server.ControleModel?.Trim() ?? string.Empty,
            BeeldModel = server.BeeldModel?.Trim() ?? string.Empty,
            Sterren = NormaliseerGetallen(server.Sterren, 0, 5),
            MaxDenktijdSeconden = NormaliseerGetallen(server.MaxDenktijdSeconden, 0, 3600),
            Omschrijvingen = NormaliseerOmschrijvingen(server.Omschrijvingen),
            // De oude lijst (van vóór de splitsing per onderdeel) gaat op in de nieuwe: een
            // favoriet van toen is er een voor elk onderdeel. Daarna is de oude lijst leeg.
            Favorieten = null,
            FavorietenPerOnderdeel = NormaliseerFavorietenPerOnderdeel(server.FavorietenPerOnderdeel, NormaliseerFavorieten(server.Favorieten)),
            Verborgen = NormaliseerFavorieten(server.Verborgen),
            HermesModel = server.HermesModel?.Trim() ?? string.Empty,
            HermesLokaalModel = server.HermesLokaalModel?.Trim() ?? string.Empty,
            VertaalModel = server.VertaalModel?.Trim() ?? string.Empty,
        };
    }

    /// <summary>
    /// Alleen bekende onderdelen, per onderdeel zonder lege of dubbele namen. Zijn er nog oude favorieten (één lijst
    /// voor alles), dan komen die bij elk onderdeel. Niets over = null.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? NormaliseerFavorietenPerOnderdeel(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? perOnderdeel,
        IReadOnlyList<string>? oud)
    {
        var schoon = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var onderdeel in Onderdelen.Alle)
        {
            var lijst = new List<string>();
            if (perOnderdeel is not null && perOnderdeel.TryGetValue(onderdeel, out var bewaard))
            {
                lijst.AddRange(bewaard);
            }

            if (oud is not null)
            {
                lijst.AddRange(oud);
            }

            if (NormaliseerFavorieten(lijst) is { } namen)
            {
                schoon[onderdeel] = namen;
            }
        }

        return schoon.Count > 0 ? schoon : null;
    }

    /// <summary>Lege en dubbele namen eruit; een lege lijst wordt null.</summary>
    private static IReadOnlyList<string>? NormaliseerFavorieten(IReadOnlyList<string>? favorieten)
    {
        var schoon = favorieten?
            .Where(naam => !string.IsNullOrWhiteSpace(naam))
            .Select(naam => naam.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return schoon is { Count: > 0 } ? schoon : null;
    }

    /// <summary>Lege modelnamen en lege/te lange notities eruit; een lege lijst wordt null.</summary>
    private static IReadOnlyDictionary<string, string>? NormaliseerOmschrijvingen(IReadOnlyDictionary<string, string>? waarden)
    {
        if (waarden is null)
        {
            return null;
        }

        var schoon = waarden
            .Where(paar => !string.IsNullOrWhiteSpace(paar.Key) && !string.IsNullOrWhiteSpace(paar.Value))
            .ToDictionary(
                paar => paar.Key.Trim(),
                paar => paar.Value.Trim().Length > 2000 ? paar.Value.Trim()[..2000] : paar.Value.Trim(),
                StringComparer.OrdinalIgnoreCase);

        return schoon.Count > 0 ? schoon : null;
    }

    /// <summary>
    /// Lege modelnamen en waarden buiten bereik eruit; een lege lijst wordt
    /// null, zodat een verse installatie geen leeg blokje in ai.json krijgt.
    /// </summary>
    private static IReadOnlyDictionary<string, int>? NormaliseerGetallen(IReadOnlyDictionary<string, int>? waarden, int min, int max)
    {
        if (waarden is null)
        {
            return null;
        }

        var schoon = waarden
            .Where(paar => !string.IsNullOrWhiteSpace(paar.Key))
            .ToDictionary(paar => paar.Key.Trim(), paar => Math.Clamp(paar.Value, min, max), StringComparer.OrdinalIgnoreCase);

        return schoon.Count > 0 ? schoon : null;
    }

    private AiSettings Lees()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return AiSettings.Default;
            }

            var settings = JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(_path), Options);
            return settings is null ? AiSettings.Default : Normaliseer(settings);
        }
        catch (Exception)
        {
            // Kapot of onleesbaar bestand: terug naar de standaard, en de
            // eerstvolgende keer opslaan zet het weer goed.
            return AiSettings.Default;
        }
    }
}
