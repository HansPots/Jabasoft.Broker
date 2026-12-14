namespace Jabasoft.Broker;

/// <summary>
/// Eén opdracht zoals de Brug hem aanbiedt. <paramref name="Soort"/> is "beeld" (standaard), "video", "prompt",
/// "tekst", "film", "service" of "comfy"; <paramref name="Id"/> mag de aanvrager zelf kiezen, zodat hij de opdracht meteen kan volgen.
/// </summary>
internal sealed record NieuwBeeld(
    string Prompt, string? Negatief = null, int Breedte = 1024, int Hoogte = 1024, int? Seed = null, string? Model = null,
    string? Soort = null, string? Id = null, BeeldDetails? Details = null);

/// <summary>Nieuwe beelden, met de voorkeuren van de Brug die de planner nodig heeft.</summary>
internal sealed record NieuweBeelden(NieuwBeeld[] Opdrachten, bool? Groeperen = null, int? OntlaadNa = null);

internal sealed record BeeldWijziging(string? Prompt = null, string? Negatief = null, int? Seed = null, string? Model = null, BeeldDetails? Details = null);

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

        groep.MapGet("/{id}/stand", (string id, BeeldWachtrij rij) =>
            rij.Stand(id) is { } stand ? Results.Ok(stand) : Results.NotFound());

        groep.MapPost("", (NieuweBeelden nieuw, BeeldWachtrij rij) =>
        {
            if (nieuw.Opdrachten is not { Length: > 0 } || nieuw.Opdrachten.Any(o => string.IsNullOrWhiteSpace(o.Prompt)))
            {
                return Results.BadRequest(new { fout = "Geen omschrijving." });
            }

            if (nieuw.Opdrachten.Any(o => o.Soort is not (null or BeeldOpdrachtRegel.Beeld or BeeldOpdrachtRegel.Video
                    or BeeldOpdrachtRegel.Schrijven or BeeldOpdrachtRegel.Tekst or BeeldOpdrachtRegel.Film
                    or BeeldOpdrachtRegel.Service or BeeldOpdrachtRegel.Comfy)))
            {
                return Results.BadRequest(new { fout = "Onbekende soort opdracht." });
            }

            if (nieuw.Opdrachten.Any(o => o.Soort is BeeldOpdrachtRegel.Film or BeeldOpdrachtRegel.Service or BeeldOpdrachtRegel.Comfy
                    && string.IsNullOrWhiteSpace(o.Details?.Opdracht)))
            {
                return Results.BadRequest(new { fout = "De opdracht zelf ontbreekt." });
            }

            rij.Instellen(nieuw.Groeperen, nieuw.OntlaadNa);
            rij.VoegToe(nieuw.Opdrachten.Select(o => new BeeldOpdrachtRegel
            {
                Id = o.Id is { Length: > 0 and <= 32 } id ? id : Guid.NewGuid().ToString("N")[..8],
                Soort = o.Soort ?? BeeldOpdrachtRegel.Beeld,
                Details = o.Details ?? new(),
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
            rij.Wijzig(id, w.Prompt, w.Negatief, w.Seed, w.Model, w.Details);
            return rij.Stand();
        });

        groep.MapDelete("/{id}", (string id, BeeldWachtrij rij) => { rij.Verwijder(id); return rij.Stand(); });
        groep.MapPost("/{id}/neemnu", (string id, BeeldWachtrij rij) => { rij.NeemNu(id); return rij.Stand(); });
        groep.MapPost("/{id}/verplaats", (string id, BeeldVerplaatsing v, BeeldWachtrij rij) => { rij.Verplaats(id, v.Richting); return rij.Stand(); });
        groep.MapPost("/{id}/annuleer", (string id, BeeldWachtrij rij) => { rij.ZieAf(id); return rij.Stand(); });
        groep.MapPost("/{id}/dupliceer", (string id, BeeldWachtrij rij) => { rij.Dupliceer(id); return rij.Stand(); });
        groep.MapPost("/{id}/opnieuw", (string id, BeeldWachtrij rij) => { rij.Opnieuw(id); return rij.Stand(); });
    }
}
