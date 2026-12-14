using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jabasoft.Base.AiBroker;

namespace Jabasoft.Broker;

/// <summary>
/// Wat de beeldwachtrij per soort opdracht doet. Elke methode geeft de melding die na afloop bij de opdracht staat; een
/// fout van de opdracht zelf is een <see cref="BeeldOpdrachtMislukt"/> (de rij gaat dan gewoon door).
/// </summary>
internal sealed partial class BeeldWachtrij
{
    /// <summary>De videowerkstromen rekenen met 16 beelden per seconde, vóór de tussenbeelden.</summary>
    private const int Fps = 16;

    private static bool Taalwerk(BeeldOpdrachtRegel o) => o.Soort is BeeldOpdrachtRegel.Schrijven or BeeldOpdrachtRegel.Tekst;

    /// <summary>Wat er voor een opdracht geladen moet zijn: opdrachten met dezelfde sleutel kosten geen wissel.</summary>
    private static string Sleutel(BeeldOpdrachtRegel o) => o.Soort switch
    {
        BeeldOpdrachtRegel.Video => "video",
        BeeldOpdrachtRegel.Comfy => "comfy:" + o.Details.Werkstroom,
        BeeldOpdrachtRegel.Film => "film",
        BeeldOpdrachtRegel.Beeld or BeeldOpdrachtRegel.Service => "beeld:" + o.Model,
        _ => "taal:" + o.Model,
    };

    /// <summary>Het taalmodel dat nu bij deze vraag hoort: de eigen keuze, anders dat voor de taak, anders het chatmodel.</summary>
    private (AiProvider Provider, string Url, string Model) Taalkeuze(BeeldDetails details)
    {
        var instellingen = _settings.Current;
        var server = instellingen.Active;
        var model = details.TaalModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            model = details.Taak == "beeldModel" ? server.BeeldModel : server.VertaalModel;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            model = server.ChatModel;
        }

        return (instellingen.Provider, server.Url, model ?? "");
    }

    // ---------------------------------------------------------------- beeld

    private async Task<string?> BeeldAsync(BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag)
    {
        var (bestand, seed) = await TekenAsync(o, o, vraag, "", 1);
        lock (_slot)
        {
            o.Bestand = bestand;
            o.Seed ??= seed;
        }

        return seed is { } s ? $"seed {s}" : null;
    }

    /// <summary>
    /// Laat de beeldservice <paramref name="beeld"/> tekenen en houdt bij <paramref name="o"/> de stand bij; de voortgang
    /// loopt tot <paramref name="deel"/>. De aanroeper heeft de beurt en het slot van de service.
    /// </summary>
    private async Task<(string Bestand, int? Seed)> TekenAsync(
        BeeldOpdrachtRegel beeld, BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag, string voorvoegsel, double deel)
    {
        await LmStudioContext.OntlaadAllesAsync(vraag.Token);
        o.Melding = voorvoegsel + "De beeldservice klaarzetten…";
        _kaart.KanGeladenZijn();
        await _service.KlaarZettenAsync(beeld.Model, vraag.Token);
        var jobId = await _service.PlaatsAsync(beeld, vraag.Token);
        return await _service.VolgAsync(
            jobId,
            (stap, voortgang) =>
            {
                o.Melding = voorvoegsel + stap;
                o.Voortgang = voortgang * deel;
                _wachtrij.ZetVoortgang(vraag, o.Voortgang);
            },
            vraag.Token);
    }

    // ---------------------------------------------------------------- video

    /// <summary>
    /// Een video in beide fasen achter elkaar (voorvertoning, dan afmaken met de tussenstand daarvan). Zonder bronbeeld
    /// (Tekst naar video) tekent de beeldservice eerst een beginbeeld bij de prompt. Het resultaat komt in de galerij.
    /// </summary>
    private async Task<string?> VideoAsync(BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag)
    {
        var details = o.Details;
        var metBegin = string.IsNullOrWhiteSpace(details.Bron);
        var bron = details.Bron;
        var van = 0.0;
        if (metBegin)
        {
            // Zoals Tekst naar video: rond 1 megapixel in de verhouding van de video.
            var schaal = Math.Sqrt(1024.0 * 1024 / (o.Breedte * o.Hoogte));
            (bron, _) = await TekenAsync(
                new BeeldOpdrachtRegel
                {
                    Prompt = o.Prompt,
                    Breedte = (int)Math.Round(o.Breedte * schaal / 64) * 64,
                    Hoogte = (int)Math.Round(o.Hoogte * schaal / 64) * 64,
                },
                o, vraag, "Beginbeeld: ", 0.1);
            van = 0.1;
        }
        else if (!File.Exists(bron))
        {
            throw new BeeldOpdrachtMislukt($"Het beeld {Path.GetFileName(bron)} bestaat niet meer.");
        }

        lock (_slot)
        {
            o.Seed ??= Random.Shared.Next(0, int.MaxValue);
        }

        var midden = van + ((1 - van) * 0.4);
        string? mp4 = null;
        o.Melding = "ComfyUI starten…";
        await _comfy.ReeksAsync(vraag, async draai =>
        {
            var fase1 = await FaseAsync(draai, o, vraag, "_fase1", Invoer(o, bron!), "Voorvertoning: ", van, midden);
            var latent = fase1.FirstOrDefault(b => b.EndsWith(".latent", StringComparison.OrdinalIgnoreCase));
            if (latent is null || !fase1.Any(b => b.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
            {
                throw new BeeldOpdrachtMislukt("ComfyUI gaf geen voorvertoning of tussenstand terug.");
            }

            var invoer = Invoer(o, bron!);
            invoer["latent"] = JsonSerializer.SerializeToElement(latent);
            invoer["tussenbeelden"] = JsonSerializer.SerializeToElement(details.Tussenbeelden);
            var fase2 = await FaseAsync(draai, o, vraag, "_fase2", invoer, "Afmaken: ", midden, 1);
            mp4 = fase2.FirstOrDefault(b => b.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                  ?? throw new BeeldOpdrachtMislukt("ComfyUI gaf geen video terug.");
        });

        var frames = (details.Seconden * Fps / 4 * 4 * details.Tussenbeelden) + 1;
        var bestand = _service.ZetVideoInGalerij(mp4!, o, metBegin ? null : bron, frames);
        lock (_slot)
        {
            o.Bestand = bestand;
        }

        return $"seed {o.Seed}";
    }

    private static Dictionary<string, JsonElement> Invoer(BeeldOpdrachtRegel o, string bron)
    {
        var invoer = new Dictionary<string, object>
        {
            ["bronbeeld"] = bron,
            ["prompt"] = o.Prompt,
            ["seconden"] = o.Details.Seconden,
            ["breedte"] = o.Breedte,
            ["hoogte"] = o.Hoogte,
            ["seed"] = o.Seed!.Value,
            ["kwaliteit"] = o.Details.Kwaliteit,
        };
        if (o.Negatief.Length > 0)
        {
            invoer["negatief"] = o.Negatief;
        }

        return invoer.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
    }

    /// <summary>Eén fase in ComfyUI; de voortgang komt in het deel <paramref name="van"/> tot <paramref name="tot"/>.</summary>
    private async Task<IReadOnlyList<string>> FaseAsync(
        ComfyStap draai, BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag, string fase,
        Dictionary<string, JsonElement> invoer, string voorvoegsel, double van, double tot)
    {
        try
        {
            var taak = await draai(
                new ComfyTaakVerzoek(o.Details.Werkstroom + fase, invoer, o.Applicatie),
                stand =>
                {
                    o.Melding = voorvoegsel + stand.Stand;
                    o.Voortgang = van + ((tot - van) * (stand.Voortgang ?? 0));
                });
            return taak.Bestanden;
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
    }

    // ---------------------------------------------------------------- taalmodel

    /// <summary>Een prompt laten schrijven of een beeld laten lezen; de tekst komt bij de opdracht te staan.</summary>
    private async Task<string?> TaalAsync(
        BeeldOpdrachtRegel o, AiWachtrij.Vraag vraag, (AiProvider Provider, string Url, string Model) keuze)
    {
        var details = o.Details;
        if (keuze.Model.Length == 0)
        {
            throw new BeeldOpdrachtMislukt("Er is geen model voor deze taak ingesteld (Instellingen).");
        }

        var berichten = details.Berichten?.ToList() ?? [];
        if (berichten.Count == 0)
        {
            throw new BeeldOpdrachtMislukt("Er is geen vraag voor het model.");
        }

        if (o.Soort == BeeldOpdrachtRegel.Tekst)
        {
            if (details.Bron is not { } pad || !File.Exists(pad))
            {
                throw new BeeldOpdrachtMislukt("Het beeld bestaat niet meer.");
            }

            if (keuze.Model.Contains("embed", StringComparison.OrdinalIgnoreCase))
            {
                throw new BeeldOpdrachtMislukt($"{keuze.Model} is een embeddingmodel en kan geen beelden lezen. Kies een beeldmodel bij Instellingen.");
            }

            var beeld = Convert.ToBase64String(await File.ReadAllBytesAsync(pad, vraag.Token));
            berichten[^1] = berichten[^1] with { Images = [beeld] };
        }

        o.Melding = o.Soort == BeeldOpdrachtRegel.Tekst ? "Het model bekijkt het beeld…" : "Het taalmodel schrijft de prompt…";

        using var tijd = CancellationTokenSource.CreateLinkedTokenSource(vraag.Token);
        tijd.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(details.MaxMinuten, 1, 30)));
        var maxDenktijd = _settings.MaxDenktijd(keuze.Provider, keuze.Model);
        var klok = Stopwatch.StartNew();
        var tekst = new StringBuilder();
        long vraagTokens = 0, antwoordTokens = 0;
        string? fout = null;
        try
        {
            await foreach (var stukje in _stream.ChatAsync(keuze.Provider, keuze.Url, keuze.Model, berichten, details.Temperatuur, tijd.Token))
            {
                _wachtrij.Voortgang(vraag, stukje);
                if (!stukje.Thinking && stukje.Text is { Length: > 0 } stuk)
                {
                    tekst.Append(stuk);
                }

                fout = stukje.ErrorMessage ?? fout;
                if (stukje.Done)
                {
                    vraagTokens = stukje.PromptTokens;
                    antwoordTokens = stukje.CompletionTokens;
                }
                else if (tekst.Length == 0 && maxDenktijd > 0 && klok.Elapsed.TotalSeconds > maxDenktijd)
                {
                    fout = $"{keuze.Model} dacht langer na dan de ingestelde {maxDenktijd} s - antwoord afgebroken.";
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!vraag.Token.IsCancellationRequested)
        {
            fout = "Het model deed er te lang over.";
        }

        if (fout is not null)
        {
            throw new BeeldOpdrachtMislukt(fout);
        }

        if (vraagTokens > 0 || antwoordTokens > 0)
        {
            await _usage.RecordAsync(Taalapplicatie(o), keuze.Model, vraagTokens, antwoordTokens, details.Onderdeel, vraag.Token);
        }

        if (tekst.ToString().Trim().Length == 0)
        {
            throw new BeeldOpdrachtMislukt("Het model gaf geen antwoord.");
        }

        lock (_slot)
        {
            o.Resultaat = tekst.ToString();
        }

        return $"gelezen door {keuze.Model}";
    }

    /// <summary>De naam waaronder een taalvraag in Nu bezig en het verbruik staat: die van de Brug is ImageFunn.</summary>
    private static string Taalapplicatie(BeeldOpdrachtRegel o) => o.Applicatie == Reeks ? "ImageFunn" : o.Applicatie;
}
