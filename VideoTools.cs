using System.ComponentModel;
using System.Text.Json;
using Jabasoft.Base.Logging;
using ModelContextProtocol.Server;

namespace Jabasoft.Broker;

/// <summary>
/// MCP-tool "video": laat een beeld bewegen met Wan 2.2 A14B via ComfyUI, zodat Hermes en Claude Code een korte clip
/// kunnen maken zonder clouddienst. Het werk zelf doet <see cref="ComfyBeheer"/>, precies zoals voor de Brug: de taak
/// gaat door de wachtrij met de videokaart voor zich alleen (LM Studio leeg, beeldservice ontladen), ComfyUI start,
/// maakt de video en stopt daarna weer. Staat de werkplaats open, dan gaat de taak rechtstreeks naar die ComfyUI.
/// De tool wacht tot de video klaar is en geeft het pad terug; hangt de aanvrager op, dan wordt de taak geannuleerd.
/// </summary>
[McpServerToolType]
internal sealed class VideoTools(ComfyBeheer comfy, IHttpContextAccessor verzoek, ActivityLog log)
{
    private const string Werkstroom = "wan22_a14b_i2v";
    private static readonly TimeSpan MaxWachten = TimeSpan.FromMinutes(45);

    [McpServerTool(Name = "video")]
    [Description("Maakt van een afbeelding op deze computer een korte video (Wan 2.2 A14B via ComfyUI, 32 beelden per seconde met tussenbeelden) en geeft het pad van het MP4-bestand terug. Beschrijf de beweging bij voorkeur in het Engels en concreet (wat beweegt er, hoe beweegt de camera), bijvoorbeeld 'the red car slowly drives forward, the camera tracks alongside, cinematic'. Duurt meestal 2 tot 5 minuten; zolang wachten andere AI-vragen op deze computer.")]
    public async Task<string> Video(
        [Description("Volledig pad van de afbeelding die moet bewegen (png, jpg of webp), bijvoorbeeld een uitkomst van de tool 'teken'.")] string afbeelding,
        [Description("Wat er beweegt en hoe de camera beweegt, liefst in het Engels.")] string omschrijving,
        [Description("Lengte in seconden (1-8, standaard 3). Langer duurt evenredig langer.")] double seconden = 3,
        [Description("Breedte in pixels (256-1280, standaard 832; liggend 832x480 werkt het best).")] int breedte = 832,
        [Description("Hoogte in pixels (256-1280, standaard 480).")] int hoogte = 480,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(afbeelding) || !File.Exists(afbeelding))
        {
            return $"Afbeelding niet gevonden: {afbeelding}. Geef het volledige pad van een bestaand png-, jpg- of webp-bestand.";
        }

        if (string.IsNullOrWhiteSpace(omschrijving))
        {
            return "Geen omschrijving: zeg wat er moet bewegen.";
        }

        var invoer = new Dictionary<string, object>
        {
            ["bronbeeld"] = Path.GetFullPath(afbeelding),
            ["prompt"] = omschrijving.Trim(),
            ["seconden"] = Math.Clamp(seconden, 1, 8),
            ["breedte"] = Math.Clamp(breedte, 256, 1280),
            ["hoogte"] = Math.Clamp(hoogte, 256, 1280),
        };
        var naam = McpAanroeper.Naam(verzoek.HttpContext);
        var taak = comfy.StartTaak(new ComfyTaakVerzoek(
            Werkstroom,
            invoer.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
            naam,
            "Video"));
        log.Add("broker", $"Video voor {naam}: {omschrijving.Trim()}");

        var klok = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (taak.Afgerond is null)
            {
                if (klok.Elapsed > MaxWachten)
                {
                    comfy.AnnuleerTaak(taak.Id);
                    return $"De video duurde langer dan {MaxWachten.TotalMinutes:0} minuten en is afgebroken.";
                }

                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // De aanvrager hing op: dan ook de taak niet laten doorlopen.
            comfy.AnnuleerTaak(taak.Id);
            throw;
        }

        if (taak.Status != "klaar" || taak.Bestanden.FirstOrDefault(b => b.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) is not { } mp4)
        {
            return taak.Status == "geannuleerd"
                ? "De video is geannuleerd."
                : $"De video is mislukt: {taak.Fout ?? "er kwam geen MP4-bestand uit."}";
        }

        var duur = (taak.Afgerond.Value - taak.Aangemeld).TotalSeconds;
        return $"Klaar in {duur:0} seconden. De video staat in: {mp4}";
    }
}
