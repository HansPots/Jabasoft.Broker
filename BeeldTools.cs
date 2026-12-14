using System.ComponentModel;
using Jabasoft.Base.Logging;
using ModelContextProtocol.Server;

namespace Jabasoft.Broker;

/// <summary>
/// MCP-tool "teken": maakt een afbeelding met de lokale beeldservice van ImageFunn, zodat Hermes en Claude Code kunnen
/// tekenen zonder clouddienst. De opdracht gaat in de beeldwachtrij van de broker (<see cref="BeeldWachtrij"/>), vóór
/// een reeks van de Brug; het beeld komt in de uitvoermap van de Brug en dus in zijn galerij.
/// </summary>
[McpServerToolType]
internal sealed class BeeldTools(BeeldWachtrij beelden, IHttpContextAccessor verzoek, ActivityLog log)
{
    [McpServerTool(Name = "teken")]
    [Description("Tekent een afbeelding op deze computer met de beeldservice van ImageFunn en geeft het pad van het PNG-bestand terug. Schrijf de omschrijving bij voorkeur in het Engels en concreet (onderwerp, stijl, licht), bijvoorbeeld 'a red sports car on a coastal road at sunset, photorealistic'. Duurt meestal 30 seconden tot een paar minuten.")]
    public async Task<string> Teken(
        [Description("Wat er op de afbeelding moet staan, liefst in het Engels.")] string omschrijving,
        [Description("Breedte in pixels (256-2048, standaard 1024).")] int breedte = 1024,
        [Description("Hoogte in pixels (256-2048, standaard 1024).")] int hoogte = 1024,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(omschrijving))
        {
            return "Geen omschrijving: zeg wat er getekend moet worden.";
        }

        var naam = McpAanroeper.Naam(verzoek.HttpContext);
        // "Brug" is de naam van de reeks; wie hier wacht, gaat daarvoor.
        naam = naam == "Brug" ? "MCP" : naam;
        var opdracht = new BeeldOpdrachtRegel
        {
            Applicatie = naam,
            Prompt = omschrijving.Trim(),
            Breedte = Math.Clamp(breedte, 256, 2048),
            Hoogte = Math.Clamp(hoogte, 256, 2048),
        };
        log.Add("broker", $"Tekenen gevraagd door {naam}");
        beelden.VoegToe([opdracht]);

        var klaar = await beelden.WachtOpAsync(opdracht.Id, ct);
        return klaar switch
        {
            { Status: BeeldOpdrachtRegel.Klaar, Bestand: { } bestand } =>
                $"Klaar. De afbeelding staat in: {bestand}\n\n![{opdracht.Prompt}]({new Uri(bestand).AbsoluteUri})",
            { Status: BeeldOpdrachtRegel.Gestopt } => "Het tekenen is geannuleerd.",
            _ => "Het tekenen is mislukt" + (string.IsNullOrWhiteSpace(klaar.Melding) ? "." : ": " + klaar.Melding),
        };
    }
}
