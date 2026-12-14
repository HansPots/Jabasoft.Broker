using System.ComponentModel;
using Jabasoft.Base.Logging;
using ModelContextProtocol.Server;

namespace Jabasoft.Broker;

/// <summary>
/// MCP-tool "video": laat een beeld bewegen met Wan 2.2 A14B via ComfyUI, zodat Hermes en Claude Code een korte clip
/// kunnen maken zonder clouddienst. De opdracht gaat in de beeldwachtrij van de broker (<see cref="BeeldWachtrij"/>),
/// net als die van de Brug: daar komt hij vóór een wachtende reeks en de video staat daarna ook in de galerij van
/// ImageFunn. De tool wacht tot de video klaar is en geeft het pad terug; hangt de aanvrager op, dan stopt de opdracht.
/// </summary>
[McpServerToolType]
internal sealed class VideoTools(BeeldWachtrij beelden, IHttpContextAccessor verzoek, ActivityLog log)
{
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

        // "Brug" is in de wachtrij de reeks; wat hier binnenkomt wacht iemand op.
        var naam = McpAanroeper.Naam(verzoek.HttpContext) is var aanroeper && aanroeper != "Brug" ? aanroeper : "MCP";
        var opdracht = new BeeldOpdrachtRegel
        {
            Soort = BeeldOpdrachtRegel.Video,
            Applicatie = naam,
            Prompt = omschrijving.Trim(),
            Breedte = Math.Clamp(breedte, 256, 1280),
            Hoogte = Math.Clamp(hoogte, 256, 1280),
            Model = "comfy_a14b",
            Details = new BeeldDetails(Bron: Path.GetFullPath(afbeelding), Seconden: (int)Math.Round(Math.Clamp(seconden, 1, 8))),
        };
        log.Add("broker", $"Video voor {naam}: {omschrijving.Trim()}");

        var klok = System.Diagnostics.Stopwatch.StartNew();
        beelden.VoegToe([opdracht]);
        using var tijd = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tijd.CancelAfter(MaxWachten);
        try
        {
            var uit = await beelden.WachtOpAsync(opdracht.Id, tijd.Token);
            return uit.Status == BeeldOpdrachtRegel.Klaar
                ? $"Klaar in {klok.Elapsed.TotalSeconds:0} seconden. De video staat in: {uit.Bestand}"
                : $"De video is niet gemaakt: {uit.Melding ?? uit.Status}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"De video duurde langer dan {MaxWachten.TotalMinutes:0} minuten en is afgebroken.";
        }
    }
}
