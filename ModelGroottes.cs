using System.Text.Json;
using Jabasoft.Base.AiBroker;

namespace Jabasoft.Broker;

/// <summary>Een model met wat de server over zijn omvang weet: bytes op schijf en het aantal parameters zoals de server het schrijft ("12B", "567M").</summary>
public sealed record ModelGrootte(string Naam, long Bytes, string? Parameters);

public sealed record ModelGrootteLijst(bool Success, List<ModelGrootte> Models, string? ErrorMessage);

/// <summary>
/// Hoe groot de modellen op de ingestelde AI-server zijn, zodat een scherm kan zeggen of een model in het
/// videogeheugen past. LM Studio vertelt dat via zijn eigen /api/v1/models, Ollama via /api/tags.
/// </summary>
internal static class ModelGroottes
{
    public static async Task<ModelGrootteLijst> HaalAsync(HttpClient http, AiProvider provider, string serverUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return new(false, [], "No server URL configured.");
        }

        var ollama = provider == AiProvider.Ollama;
        try
        {
            using var antwoord = await http.GetAsync(serverUrl.TrimEnd('/') + (ollama ? "/api/tags" : "/api/v1/models"), ct);
            if (!antwoord.IsSuccessStatusCode)
            {
                return new(false, [], $"The server returned {(int)antwoord.StatusCode}.");
            }

            using var document = JsonDocument.Parse(await antwoord.Content.ReadAsStringAsync(ct));
            if (!document.RootElement.TryGetProperty("models", out var modellen))
            {
                return new(false, [], "The server gave no model list.");
            }

            var lijst = new List<ModelGrootte>();
            foreach (var model in modellen.EnumerateArray())
            {
                var naam = Tekst(model, ollama ? "name" : "key");
                if (naam is null || !model.TryGetProperty(ollama ? "size" : "size_bytes", out var grootte) || !grootte.TryGetInt64(out var bytes))
                {
                    continue;
                }

                var parameters = ollama
                    ? model.TryGetProperty("details", out var details) ? Tekst(details, "parameter_size") : null
                    : Tekst(model, "params_string");
                lijst.Add(new(naam, bytes, parameters));
            }

            return new(true, lijst, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return new(false, [], ex.Message);
        }
    }

    private static string? Tekst(JsonElement element, string veld) =>
        element.TryGetProperty(veld, out var waarde) && waarde.ValueKind == JsonValueKind.String ? waarde.GetString() : null;
}
