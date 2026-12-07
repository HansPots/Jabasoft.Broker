namespace Jabasoft.Broker;

/// <summary>De API voor beurten op de videokaart voor beeldopdrachten - zie <see cref="BeeldBeurten"/>.</summary>
internal static class BeurtEndpoints
{
    public static void MapBeurten(this WebApplication app)
    {
        app.MapPost("/api/beurt", (BeurtVerzoek verzoek, BeeldBeurten beurten) =>
        {
            var beurt = beurten.Vraag(verzoek);
            return Results.Ok(beurten.Stand(beurt.Id));
        });

        app.MapGet("/api/beurt/{id}", (string id, BeeldBeurten beurten) =>
            beurten.Stand(id) is { } stand ? Results.Ok(stand) : Results.NotFound());

        app.MapPost("/api/beurt/{id}/opdracht", (string id, BeurtOpdracht opdracht, BeeldBeurten beurten) =>
            !string.IsNullOrWhiteSpace(opdracht.JobId) && beurten.Opdracht(id, opdracht.JobId)
                ? Results.Ok()
                : Results.Conflict(new { fout = "Deze beurt loopt niet (meer)." }));

        app.MapPost("/api/beurt/{id}/klaar", (string id, BeeldBeurten beurten) =>
            beurten.Klaar(id) ? Results.Ok() : Results.NotFound());
    }
}
