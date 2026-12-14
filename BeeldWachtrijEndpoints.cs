namespace Jabasoft.Broker;

/// <summary>Eén los beeld zoals de Brug het aanbiedt.</summary>
internal sealed record NieuwBeeld(string Prompt, string? Negatief = null, int Breedte = 1024, int Hoogte = 1024, int? Seed = null, string? Model = null);

/// <summary>Nieuwe beelden, met de voorkeuren van de Brug die de planner nodig heeft.</summary>
internal sealed record NieuweBeelden(NieuwBeeld[] Opdrachten, bool? Groeperen = null, int? OntlaadNa = null);

internal sealed record BeeldWijziging(string? Prompt = null, string? Negatief = null, int? Seed = null, string? Model = null);

internal sealed record BeeldInstelling(bool? Groeperen = null, int? OntlaadNa = null);

internal sealed record BeeldVerplaatsing(int Richting);

/// <summary>
/// De API van de beeldwachtrij - zie <see cref="BeeldWachtrij"/>. Elke aanroep geeft de stand van na de wijziging terug.
/// </summary>
internal static class BeeldWachtrijEndpoints
{
    public static void MapBeeldWachtrij(this WebApplication app)
    {
        var groep = app.MapGroup("/api/beeldwachtrij");

        groep.MapGet("", (BeeldWachtrij rij) => rij.Stand());

        groep.MapPost("", (NieuweBeelden nieuw, BeeldWachtrij rij) =>
        {
            if (nieuw.Opdrachten is not { Length: > 0 } || nieuw.Opdrachten.Any(o => string.IsNullOrWhiteSpace(o.Prompt)))
            {
                return Results.BadRequest(new { fout = "Geen omschrijving." });
            }

            rij.Instellen(nieuw.Groeperen, nieuw.OntlaadNa);
            rij.VoegToe(nieuw.Opdrachten.Select(o => new BeeldOpdrachtRegel
            {
                Prompt = o.Prompt.Trim(),
                Negatief = o.Negatief?.Trim() ?? string.Empty,
                Breedte = Math.Clamp(o.Breedte, 256, 2048),
                Hoogte = Math.Clamp(o.Hoogte, 256, 2048),
                Seed = o.Seed,
                Model = o.Model?.Trim() ?? string.Empty,
            }));
            return Results.Ok(rij.Stand());
        });

        groep.MapPut("/instelling", (BeeldInstelling instelling, BeeldWachtrij rij) =>
        {
            rij.Instellen(instelling.Groeperen, instelling.OntlaadNa);
            return rij.Stand();
        });

        groep.MapPost("/pauzeer", (BeeldWachtrij rij) => { rij.Pauzeer(); return rij.Stand(); });
        groep.MapPost("/hervat", (BeeldWachtrij rij) => { rij.Hervat(); return rij.Stand(); });
        groep.MapPost("/stop", (BeeldWachtrij rij) => { rij.StopHuidige(); return rij.Stand(); });
        groep.MapPost("/wis", (BeeldWachtrij rij) => { rij.Wis(); return rij.Stand(); });

        groep.MapPut("/{id}", (string id, BeeldWijziging w, BeeldWachtrij rij) =>
        {
            rij.Wijzig(id, w.Prompt, w.Negatief, w.Seed, w.Model);
            return rij.Stand();
        });

        groep.MapDelete("/{id}", (string id, BeeldWachtrij rij) => { rij.Verwijder(id); return rij.Stand(); });
        groep.MapPost("/{id}/verplaats", (string id, BeeldVerplaatsing v, BeeldWachtrij rij) => { rij.Verplaats(id, v.Richting); return rij.Stand(); });
        groep.MapPost("/{id}/dupliceer", (string id, BeeldWachtrij rij) => { rij.Dupliceer(id); return rij.Stand(); });
        groep.MapPost("/{id}/opnieuw", (string id, BeeldWachtrij rij) => { rij.Opnieuw(id); return rij.Stand(); });
    }
}
