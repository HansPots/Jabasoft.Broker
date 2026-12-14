using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jabasoft.Broker;

/// <summary>
/// Opdrachten voor de beeldservice zoals de Brug ze samenstelt ("service": Tekst naar beeld, Film maken, het beginbeeld
/// van een video), een hele film uit de reeks ("film") en een losse ComfyUI-werkstroom ("comfy"). Een opdracht van de
/// service geeft de kaart terug zodra hij zelf via ComfyUI verdergaat (een film na zijn sleutelbeelden); de rest van het
/// werk loopt dan buiten de beurt, met de service nog steeds bezet.
/// </summary>
internal sealed partial class BeeldWachtrij
{
    /// <summary>Hoeveel van de voortgang de cast-beelden van een film mogen beslaan (de rest is de film zelf).</summary>
    private const double CastDeel = 0.15;

    /// <summary>Wat er na de beurt op de videokaart nog moet gebeuren; geeft de melding van de opdracht.</summary>
    private delegate Task<string?> Vervolg(CancellationToken ct);

    /// <summary>Het beeldmodel dat de service voor deze opdracht nodig heeft; null = maakt niet uit.</summary>
    private static string? ServiceModel(JsonObject opdracht)
    {
        if (opdracht["vergroot"]?.GetValueKind() == JsonValueKind.True)
        {
            return null;
        }

        var model = Waarde(opdracht, "beeldmodel") ?? "";
        // Bijsturen kan niet met FLUX.1-schnell: de service gebruikt dan RealVisXL.
        return Waarde(opdracht, "soort") == "beeld" && Waarde(opdracht, "bron_beeld") is not null && model == "flux"
            ? "realvis"
            : model;
    }

    private static string? Waarde(JsonNode? knoop, string naam) =>
        knoop?[naam] is JsonValue waarde && waarde.TryGetValue<string>(out var tekst) && tekst.Length > 0 ? tekst : null;

    private static JsonObject LeesOpdracht(BeeldOpdrachtRegel o)
    {
        try
        {
            return JsonNode.Parse(o.Details.Opdracht ?? "") as JsonObject
                   ?? throw new BeeldOpdrachtMislukt("De opdracht is onleesbaar.");
        }
        catch (JsonException)
        {
            throw new BeeldOpdrachtMislukt("De opdracht is onleesbaar.");
        }
    }

    /// <summary>
    /// Zet één opdracht bij de beeldservice en volgt hem tot hij klaar is of de kaart teruggeeft; in het laatste geval
    /// staat wat er nog moet gebeuren in het tweede deel. De voortgang komt in het deel <paramref name="van"/> tot
    /// <paramref name="tot"/>. De aanroeper heeft de beurt en het slot van de service.
    /// </summary>
    private async Task<(ServiceStand Stand, Vervolg? Daarna)> ServiceStapAsync(
        BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag, JsonObject opdracht, string voorvoegsel, double van, double tot)
    {
        await LmStudioContext.OntlaadAllesAsync(vraag.Token);
        o.Melding = voorvoegsel + "De beeldservice klaarzetten…";
        _kaart.KanGeladenZijn();
        await _service.KlaarZettenAsync(ServiceModel(opdracht), vraag.Token);
        var jobId = await _service.PlaatsRuwAsync(opdracht.ToJsonString(), vraag.Token);
        o.JobId = jobId;

        ServiceStand? laatste = null;
        void Stand(ServiceStand stand)
        {
            laatste = stand;
            o.Resultaat = stand.Json;
            o.Melding = voorvoegsel + stand.Stap;
            o.Voortgang = van + ((tot - van) * stand.Voortgang);
        }

        var looptNog = await _service.VolgOpdrachtAsync(
            jobId,
            stand =>
            {
                Stand(stand);
                _wachtrij.ZetVoortgang(vraag, o.Voortgang);
            },
            totHetEind: false,
            vraag.Token);
        if (!looptNog)
        {
            return (laatste!, null);
        }

        return (laatste!, async ct =>
        {
            await _service.VolgOpdrachtAsync(jobId, Stand, totHetEind: true, ct);
            return Afgerond(o, laatste!);
        });
    }

    /// <summary>Legt het resultaat van een klare opdracht van de service vast en geeft de melding.</summary>
    private string? Afgerond(BeeldOpdrachtRegel o, ServiceStand stand)
    {
        lock (_slot)
        {
            o.Bestand = stand.Bestand;
            o.Seed ??= stand.Seed;
        }

        return o.Soort == BeeldOpdrachtRegel.Film ? $"{o.Details.Scenes} scènes" : stand.Seed is { } seed ? $"seed {seed}" : null;
    }

    private async Task<(string? Melding, Vervolg? Daarna)> ServiceAsync(BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag)
    {
        var (stand, rest) = await ServiceStapAsync(o, vraag, LeesOpdracht(o), "", 0, 1);
        return rest is null ? (Afgerond(o, stand), null) : (null, rest);
    }

    /// <summary>
    /// Een hele film: eerst de cast-beelden die nog ontbreken (of opnieuw moeten), dan de film zelf, waarbij de
    /// beeldservice sleutelbeelden, scènes en samenvoegen doet en al gemaakte scènes hergebruikt.
    /// </summary>
    private async Task<(string? Melding, Vervolg? Daarna)> FilmAsync(BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag)
    {
        var film = LeesOpdracht(o);
        var cast = (film["cast"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var nodig = cast.Where(c => c["opnieuw"]?.GetValueKind() == JsonValueKind.True
                                    || Waarde(c, "referentie") is not { } pad || !File.Exists(pad)).ToList();
        var vanaf = 0.0;
        if (nodig.Count > 0)
        {
            await CastAsync(o, vraag, film, cast, nodig);
            vanaf = CastDeel;
        }

        ZetCastVerwijzingen(film, cast);
        film["cast"] = new JsonArray();

        var (stand, rest) = await ServiceStapAsync(o, vraag, film, "", vanaf, 1);
        return rest is null ? (Afgerond(o, stand), null) : (null, rest);
    }

    /// <summary>
    /// Maakt de referentiebeelden die nog ontbreken en zet ze in de cast. Scènes met zo'n speler, plek of voorwerp
    /// krijgen een nieuw sleutelbeeld, want het oude hoort bij het oude voorbeeld.
    /// </summary>
    private async Task CastAsync(
        BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag, JsonObject film, List<JsonObject> cast, List<JsonObject> nodig)
    {
        if (nodig.FirstOrDefault(c => string.IsNullOrWhiteSpace(Waarde(c, "beeld"))) is { } zonder)
        {
            throw new BeeldOpdrachtMislukt($"'{Waarde(zonder, "naam")}' heeft geen omschrijving voor het beeldmodel.");
        }

        // Een kopie van de filmopdracht met alleen de cast, zoals Film maken die naar de service stuurt.
        var castOpdracht = (JsonObject)film.DeepClone();
        castOpdracht["soort"] = "cast";
        castOpdracht["seed"] = Random.Shared.Next();
        castOpdracht["scenes"] = new JsonArray();

        var (stand, _) = await ServiceStapAsync(o, vraag, castOpdracht, "Cast: ", 0, CastDeel);
        using var doc = JsonDocument.Parse(stand.Json);
        if (!doc.RootElement.TryGetProperty("cast", out var gemaakt) || gemaakt.GetArrayLength() != cast.Count)
        {
            throw new BeeldOpdrachtMislukt("De beeldservice gaf de cast niet terug.");
        }

        for (var i = 0; i < cast.Count; i++)
        {
            cast[i]["referentie"] = gemaakt[i].TryGetProperty("referentie", out var r) ? r.GetString() : null;
        }

        foreach (var item in nodig)
        {
            item["opnieuw"] = false;
            var naam = Waarde(item, "naam");
            foreach (var scene in Scenes(film).Where(s => Waarde(s, "plek") == naam || Namen(s, "spelers").Contains(naam) || Namen(s, "voorwerpen").Contains(naam)))
            {
                scene["bestand"] = null;
                scene["status"] = "wachtend";
                scene["sleutel"] = null;
            }
        }
    }

    /// <summary>Zet bij elke scène de referentiebeelden van zijn spelers, plek en voorwerp, zoals Film maken dat doet.</summary>
    private static void ZetCastVerwijzingen(JsonObject film, List<JsonObject> cast)
    {
        if (cast.Count == 0)
        {
            return;
        }

        string? Pad(string soort, string? naam) =>
            cast.FirstOrDefault(c => Waarde(c, "soort") == soort && Waarde(c, "naam") == naam) is { } item
            && Waarde(item, "referentie") is { } pad && File.Exists(pad) ? pad : null;

        foreach (var scene in Scenes(film))
        {
            scene["speler_refs"] = new JsonArray([.. Namen(scene, "spelers").Select(n => Pad("speler", n)).OfType<string>().Select(p => (JsonNode)JsonValue.Create(p))]);
            scene["plek_ref"] = Pad("plek", Waarde(scene, "plek"));
            scene["voorwerp_ref"] = Namen(scene, "voorwerpen").Select(n => Pad("voorwerp", n)).FirstOrDefault(p => p is not null);
        }
    }

    private static IEnumerable<JsonObject> Scenes(JsonObject film) => (film["scenes"] as JsonArray)?.OfType<JsonObject>() ?? [];

    private static List<string?> Namen(JsonObject scene, string veld) =>
        (scene[veld] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];

    /// <summary>Eén ComfyUI-werkstroom; de gemaakte bestanden komen als JSON bij de opdracht te staan.</summary>
    private async Task<string?> ComfyOpdrachtAsync(BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag)
    {
        var invoer = LeesOpdracht(o).ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
        o.Melding = "ComfyUI starten…";
        await _comfy.ReeksAsync(vraag, async draai =>
        {
            try
            {
                var taak = await draai(
                    new ComfyTaakVerzoek(o.Details.Werkstroom, invoer, o.Applicatie),
                    stand =>
                    {
                        o.Melding = stand.Stand;
                        o.Voortgang = stand.Voortgang ?? 0;
                        _wachtrij.ZetVoortgang(vraag, o.Voortgang);
                    });
                lock (_slot)
                {
                    o.Resultaat = JsonSerializer.Serialize(taak.Bestanden);
                }
            }
            catch (InvalidOperationException ex)
            {
                // ComfyUI weigert of faalt op deze opdracht: de volgende kan gewoon.
                throw new BeeldOpdrachtMislukt(ex.Message);
            }
            catch (OperationCanceledException) when (!vraag.Token.IsCancellationRequested)
            {
                throw new BeeldOpdrachtMislukt("Onderbroken in ComfyUI.");
            }
        });
        return null;
    }
}
