namespace Jabasoft.Broker;

/// <summary>
/// De API van ComfyUI via de broker (zie <see cref="ComfyBeheer"/>):
/// <list type="bullet">
/// <item>GET  /api/comfy/status — draait hij, werkplaats open, werk buiten de Brug om, lopende taken.</item>
/// <item>GET  /api/comfy/werkstromen — de namen van de sjablonen in Comfy\werkstromen.</item>
/// <item>POST /api/comfy/taak — { werkstroom, invoer: { bronbeeld, prompt, seconden, … }, applicatie, onderdeel } → de taak.</item>
/// <item>GET  /api/comfy/taak/{id} — stand, voortgang, bestanden of fout.</item>
/// <item>POST /api/comfy/taak/{id}/annuleren — uit de wachtrij, of ComfyUI onderbreken.</item>
/// <item>POST /api/comfy/werkplaats/openen — kaart vrij, ComfyUI starten; geeft het adres van de app. Wordt er al
/// geopend, dan wacht de aanvraag mee.</item>
/// <item>POST /api/comfy/werkplaats/sluiten — ComfyUI stoppen, kaart weer vrij. Met ?alleenEigen=true blijft een
/// werkplaats waar nog iemand om vroeg open.</item>
/// </list>
/// </summary>
internal static class ComfyEndpoints
{
    public static void MapComfy(this WebApplication app)
    {
        app.MapGet("/api/comfy/status", async (ComfyBeheer comfy, CancellationToken ct) =>
            Results.Ok(await comfy.StatusAsync(ct)));

        app.MapGet("/api/comfy/werkstromen", (ComfyBeheer comfy) => Results.Ok(comfy.Werkstromen()));

        app.MapPost("/api/comfy/taak", (ComfyTaakVerzoek verzoek, ComfyBeheer comfy) =>
            string.IsNullOrWhiteSpace(verzoek.Werkstroom)
                ? Results.BadRequest(new { fout = "Geef een werkstroom op." })
                : !comfy.Werkstromen().Contains(verzoek.Werkstroom, StringComparer.OrdinalIgnoreCase)
                    ? Results.NotFound(new { fout = $"Werkstroom '{verzoek.Werkstroom}' bestaat niet." })
                    : Results.Ok(comfy.StartTaak(verzoek)));

        app.MapGet("/api/comfy/taak/{id}", (string id, ComfyBeheer comfy) =>
            comfy.Taak(id) is { } taak ? Results.Ok(taak) : Results.NotFound());

        app.MapPost("/api/comfy/taak/{id}/annuleren", (string id, ComfyBeheer comfy) =>
            comfy.AnnuleerTaak(id) ? Results.Ok() : Results.NotFound());

        app.MapPost("/api/comfy/werkplaats/openen", async (ComfyBeheer comfy, CancellationToken ct) =>
        {
            var (gelukt, tekst) = await comfy.OpenWerkplaatsAsync(ct);
            return gelukt ? Results.Ok(new { adres = tekst }) : Results.Problem(tekst, statusCode: 503);
        });

        app.MapPost("/api/comfy/werkplaats/sluiten", (ComfyBeheer comfy, bool? alleenEigen) =>
            Results.Ok(new { gesloten = comfy.SluitWerkplaats(alleenEigen == true) }));
    }
}
