using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jabasoft.Base.AiBroker;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// ComfyUI (C:\Ai\ComfyUI, alleen op 127.0.0.1:8188) als motor voor zware beeld- en videomodellen, met de broker als
/// regelaar van de videokaart. Zie Obsidian "ComfyUI via de broker — plan", fase 2. Drie manieren waarop ComfyUI de
/// kaart krijgt:
///
/// 1. <b>Een taak</b> (<see cref="StartTaak"/>): een werkstroom-sjabloon uit Comfy\werkstromen, ingevuld met de invoer
///    van de aanvrager. Loopt door de wachtrij met de beurt voor zich alleen (zoals "teken"): LM Studio leeg, de
///    beeldservice van ImageFunn ontladen, ComfyUI starten, de werkstroom draaien, en daarna ComfyUI meteen weer
///    STOPPEN. Alleen geheugen vrijgeven (/free) is niet genoeg: ComfyUI houdt de kaart dan nog deels vast en een
///    ander proces liep er in fase 1 op vast.
/// 2. <b>De werkplaats</b> (<see cref="OpenWerkplaatsAsync"/>): de gebruiker werkt zelf in de ComfyUI-app. De broker
///    maakt de kaart vrij, start ComfyUI en houdt de beurt vast tot de werkplaats sluit; zo lang wachten taalmodelvragen
///    en krijgt de beeldservice geen beurt. Taken uit de Brug gaan dan rechtstreeks naar dezelfde ComfyUI (zelfde
///    proces, zelfde modellen), achter het eigen werk in de wachtrij van ComfyUI.
/// 3. <b>Meekijken</b> (het vangnet, <see cref="ExecuteAsync"/>): draait er werk in een ComfyUI die buiten de broker
///    om gestart is, dan houdt de broker zolang de beurt vast, zodat er geen taalmodel tussendoor op de kaart komt.
///    Draait zo'n ComfyUI zonder werk, dan meldt de status dat (<see cref="ComfyStatus.DraaitBuitenom"/>); de broker
///    stopt hem dan niet zelf.
///
/// Stoppen doet de broker alleen bij een ComfyUI die hij zelf gestart heeft.
/// </summary>
internal sealed class ComfyBeheer(
    IHttpClientFactory httpClients,
    IConfiguration configuration,
    AiSettingsStore settings,
    RequestGate gate,
    AiWachtrij wachtrij,
    ActivityLog log) : BackgroundService
{
    public const string Adres = "http://127.0.0.1:8188";
    private const string BeeldServiceUrl = "http://127.0.0.1:5330";
    private static readonly TimeSpan MaxOpstartTijd = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan MaxTaakTijd = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan Kijkinterval = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, ComfyTaak> _taken = new();
    private readonly Lock _slot = new();
    private Process? _proces;
    private int _lopendeTaken;

    /// <summary>Taken die nu in de open werkplaats draaien; alleen daarop wacht het sluiten (niet op taken die op hun beurt wachten).</summary>
    private int _werkplaatsTaken;

    private TaskCompletionSource? _werkplaatsSluiten;

    /// <summary>De lopende (of laatste) opening: null als resultaat = open, anders de foutmelding.</summary>
    private TaskCompletionSource<string?>? _werkplaatsOpening;

    /// <summary>Meer dan één aanvrager heeft om deze werkplaats gevraagd: een film sluit hem dan niet.</summary>
    private bool _werkplaatsGedeeld;

    private DateTimeOffset? _werkplaatsSinds;
    private DateTimeOffset? _laatsteActiviteit;
    private bool _buitenomBezig;
    private bool _draaitBuitenom;

    /// <summary>De map van ComfyUI (met main.py en .venv); te wijzigen met ComfyUI:Map.</summary>
    public string Map => configuration["ComfyUI:Map"] is { Length: > 0 } eigen ? eigen : @"C:\Ai\ComfyUI";

    /// <summary>De werkstroom-sjablonen, naast de broker: Comfy\werkstromen\{naam}.json.</summary>
    public static string WerkstroomMap => Path.Combine(AppContext.BaseDirectory, "Comfy", "werkstromen");

    /// <summary>De gebruiker werkt zelf in de ComfyUI-app: die houdt de beurt op de videokaart al vast.</summary>
    public bool WerkplaatsOpen => _werkplaatsSluiten is { Task.IsCompleted: false } && _werkplaatsSinds is not null;

    private bool ZelfGestart => _proces is { HasExited: false };

    // ------------------------------------------------------------------ status

    public async Task<ComfyStatus> StatusAsync(CancellationToken ct)
    {
        var draait = await DraaitAsync(ct);
        return new ComfyStatus(
            draait,
            ZelfGestart,
            WerkplaatsOpen,
            _werkplaatsSinds,
            _laatsteActiviteit,
            _buitenomBezig,
            draait && _draaitBuitenom,
            Volatile.Read(ref _lopendeTaken),
            Adres,
            Map);
    }

    public IReadOnlyList<string> Werkstromen() =>
        Directory.Exists(WerkstroomMap)
            ? [.. Directory.EnumerateFiles(WerkstroomMap, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order()]
            : [];

    public ComfyTaak? Taak(string id) => _taken.TryGetValue(id, out var taak) ? taak : null;

    public bool AnnuleerTaak(string id) => _taken.TryGetValue(id, out var taak) && taak.WachtrijId is { } wid && wachtrij.Annuleer(wid);

    // ------------------------------------------------------------------ taken

    /// <summary>Meldt een taak aan en laat hem op de achtergrond lopen; de aanvrager volgt hem met <see cref="Taak"/>.</summary>
    public ComfyTaak StartTaak(ComfyTaakVerzoek verzoek)
    {
        var taak = new ComfyTaak(Guid.NewGuid().ToString("N"), verzoek.Werkstroom);
        _taken[taak.Id] = taak;
        RuimTakenOp();
        _ = Task.Run(() => VoerUitAsync(taak, verzoek));
        return taak;
    }

    /// <summary>
    /// Voor de beeldwachtrij: een paar werkstromen achter elkaar in één keer (de fasen van een video), met ComfyUI
    /// ertussen aan. De aanroeper heeft de beurt op de videokaart al, of de werkplaats staat open (dan zonder beurt).
    /// <paramref name="werk"/> krijgt de functie die één werkstroom draait; die meldt elke seconde de stand.
    /// </summary>
    public async Task ReeksAsync(AiWachtrij.Vraag vraag, Func<ComfyStap, Task> werk)
    {
        var werkplaats = WerkplaatsOpen;
        Interlocked.Increment(ref _lopendeTaken);
        if (werkplaats)
        {
            Interlocked.Increment(ref _werkplaatsTaken);
        }

        try
        {
            if (!werkplaats)
            {
                await MaakKaartVrijAsync(vraag.Token);
                if (await StartComfyAsync(vraag.Token) is { } startFout)
                {
                    // Geen fout van deze ene opdracht: de beeldwachtrij telt hem als storing.
                    throw new IOException(startFout);
                }
            }

            await werk(async (verzoek, stand) =>
            {
                var taak = new ComfyTaak(Guid.NewGuid().ToString("N"), verzoek.Werkstroom) { WachtrijId = vraag.Id };
                _taken[taak.Id] = taak;
                RuimTakenOp();
                taak.Begonnen();
                var draai = DraaiAsync(taak, verzoek, vraag);
                while (await Task.WhenAny(draai, Task.Delay(TimeSpan.FromSeconds(1))) != draai)
                {
                    stand(taak);
                }

                try
                {
                    await draai;
                }
                catch (Exception ex)
                {
                    taak.Mislukt(ex.Message);
                    throw;
                }

                taak.Klaar();
                log.Add("broker", $"ComfyUI {verzoek.Werkstroom}: klaar, {taak.Bestanden.Count} bestand(en)");
                return taak;
            });
        }
        finally
        {
            if (werkplaats)
            {
                Interlocked.Decrement(ref _werkplaatsTaken);
            }
            else
            {
                await StopComfyAsync();
            }

            Interlocked.Decrement(ref _lopendeTaken);
        }
    }

    private async Task VoerUitAsync(ComfyTaak taak, ComfyTaakVerzoek verzoek)
    {
        var vraag = wachtrij.Aanmelden(
            verzoek.Applicatie ?? "Brug",
            verzoek.Onderdeel ?? $"ComfyUI: {verzoek.Werkstroom}",
            verzoek.Werkstroom,
            "video",
            CancellationToken.None);
        taak.WachtrijId = vraag.Id;
        string? fout = "Afgebroken.";
        Interlocked.Increment(ref _lopendeTaken);
        try
        {
            if (WerkplaatsOpen)
            {
                // De werkplaats heeft de beurt al en ComfyUI draait: rechtstreeks erheen, niet stoppen na afloop. De taak
                // blijft "wachtend" tot ComfyUI eraan begint: in zijn wachtrij kan nog ander werk voor hem staan.
                Interlocked.Increment(ref _werkplaatsTaken);
                try
                {
                    await DraaiAsync(taak, verzoek, vraag, bijStart: () =>
                    {
                        wachtrij.Begonnen(vraag);
                        taak.Begonnen();
                        taak.Stand = "Bezig";
                    });
                }
                finally
                {
                    Interlocked.Decrement(ref _werkplaatsTaken);
                }
            }
            else
            {
                await gate.RunGatedAsync(
                    AiProvider.LmStudio,
                    settings.Current.LmStudio.Url,
                    null, // de kaart voor zich alleen
                    new Aanvrager(vraag.Applicatie, vraag.Id) { Deel = Voorrang.DeelVan(vraag.Applicatie, "video") },
                    async () =>
                    {
                        try
                        {
                            await MaakKaartVrijAsync(vraag.Token);
                            if (await StartComfyAsync(vraag.Token) is { } startFout)
                            {
                                throw new InvalidOperationException(startFout);
                            }

                            await DraaiAsync(taak, verzoek, vraag);
                        }
                        finally
                        {
                            await StopComfyAsync();
                        }

                        return 0;
                    },
                    vraag.Token,
                    () =>
                    {
                        wachtrij.Begonnen(vraag);
                        taak.Begonnen();
                    });
            }

            fout = null;
            taak.Klaar();
            log.Add("broker", $"ComfyUI {verzoek.Werkstroom}: klaar, {taak.Bestanden.Count} bestand(en)");
        }
        catch (OperationCanceledException) when (AiWachtrij.IsGeannuleerd(vraag))
        {
            fout = "Geannuleerd.";
            taak.Mislukt("Geannuleerd.", geannuleerd: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            fout = ex.Message;
            taak.Mislukt(ex.Message);
            log.Add("broker", $"ComfyUI {verzoek.Werkstroom} mislukt: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _lopendeTaken);
            wachtrij.Afronden(vraag, fout);
        }
    }

    /// <summary>Vult het sjabloon in, stuurt het naar ComfyUI, volgt de voortgang en zet de uitvoer in de taak.</summary>
    private async Task DraaiAsync(ComfyTaak taak, ComfyTaakVerzoek verzoek, AiWachtrij.Vraag vraag, Action? bijStart = null)
    {
        var ct = vraag.Token;
        var http = httpClients.CreateClient("comfy");
        var (werkstroom, fps, titels) = await LeesSjabloonAsync(verzoek.Werkstroom, ct);
        var invoer = await InvoerAsync(http, werkstroom.Meta, verzoek.Invoer, fps, ct);
        VulIn(werkstroom.Prompt, invoer);

        // Eerst luisteren (websocket), dan de opdracht: anders kan het eerste nieuws al voorbij zijn.
        var klant = Guid.NewGuid().ToString("N");
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:8188/ws?clientId={klant}"), ct);

        using var antwoord = await http.PostAsync(
            Adres + "/prompt",
            new StringContent(new JsonObject { ["prompt"] = werkstroom.Prompt, ["client_id"] = klant }.ToJsonString(), Encoding.UTF8, "application/json"),
            ct);
        var tekst = await antwoord.Content.ReadAsStringAsync(ct);
        if (!antwoord.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"ComfyUI weigerde de werkstroom: {Kort(tekst)}");
        }

        var promptId = JsonNode.Parse(tekst)?["prompt_id"]?.GetValue<string>()
                       ?? throw new InvalidOperationException("ComfyUI gaf geen prompt_id terug.");
        taak.PromptId = promptId;
        taak.Stand = "In de wachtrij van ComfyUI";

        using var tijd = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tijd.CancelAfter(MaxTaakTijd);
        using var afbreken = ct.Register(() => _ = OnderbreekAsync(promptId));
        try
        {
            await VolgAsync(ws, promptId, taak, vraag, titels, bijStart, tijd.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await OnderbreekAsync(promptId);
            throw new InvalidOperationException($"De taak duurde langer dan {MaxTaakTijd.TotalMinutes:0} minuten en is afgebroken.");
        }

        // De uitvoer: elk bestand dat een uitvoerblok bewaarde, met het volledige pad.
        using var geschiedenis = JsonDocument.Parse(await http.GetStringAsync($"{Adres}/history/{promptId}", ct));
        if (geschiedenis.RootElement.TryGetProperty(promptId, out var item) && item.TryGetProperty("outputs", out var uitvoer))
        {
            foreach (var blok in uitvoer.EnumerateObject())
            {
                foreach (var soort in blok.Value.EnumerateObject().Where(s => s.Value.ValueKind == JsonValueKind.Array))
                {
                    foreach (var bestand in soort.Value.EnumerateArray())
                    {
                        if (bestand.ValueKind == JsonValueKind.Object
                            && bestand.TryGetProperty("filename", out var naam)
                            && bestand.TryGetProperty("type", out var type) && type.GetString() == "output")
                        {
                            var sub = bestand.TryGetProperty("subfolder", out var s) ? s.GetString() ?? "" : "";
                            taak.Bestanden.Add(Path.Combine(Map, "output", sub, naam.GetString() ?? ""));
                        }
                    }
                }
            }
        }

        if (taak.Bestanden.Count == 0)
        {
            throw new InvalidOperationException("ComfyUI was klaar, maar er is geen uitvoerbestand gevonden.");
        }
    }

    /// <summary>Leest de berichten van ComfyUI tot deze opdracht klaar of mislukt is.</summary>
    private async Task VolgAsync(ClientWebSocket ws, string promptId, ComfyTaak taak, AiWachtrij.Vraag vraag,
        IReadOnlyDictionary<string, string> titels, Action? bijStart, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var bericht = new MemoryStream();
        while (true)
        {
            bericht.SetLength(0);
            WebSocketReceiveResult ontvangen;
            do
            {
                ontvangen = await ws.ReceiveAsync(buffer, ct);
                if (ontvangen.MessageType == WebSocketMessageType.Close)
                {
                    throw new InvalidOperationException("ComfyUI verbrak de verbinding tijdens de taak.");
                }

                bericht.Write(buffer, 0, ontvangen.Count);
            }
            while (!ontvangen.EndOfMessage);

            if (ontvangen.MessageType != WebSocketMessageType.Text)
            {
                continue; // voorbeeldbeelden tijdens het rekenen
            }

            var doc = JsonNode.Parse(Encoding.UTF8.GetString(bericht.GetBuffer(), 0, (int)bericht.Length));
            var data = doc?["data"];
            if (data?["prompt_id"]?.GetValue<string>() is { } id && id != promptId)
            {
                continue;
            }

            switch (doc?["type"]?.GetValue<string>())
            {
                case "execution_start":
                    bijStart?.Invoke();
                    break;
                case "executing" when (data?["node"]) is null:
                    return; // klaar
                case "executing":
                    var blok = data!["node"]!.GetValue<string>();
                    taak.Stand = titels.TryGetValue(blok, out var titel) ? titel : $"Blok {blok}";
                    break;
                case "progress":
                    var waarde = data?["value"]?.GetValue<int>() ?? 0;
                    var max = data?["max"]?.GetValue<int>() ?? 0;
                    var knoop = data?["node"]?.GetValue<string>() ?? "";
                    taak.Stand = $"{(titels.TryGetValue(knoop, out var t) ? t : "Bezig")}: stap {waarde} van {max}";
                    if (max > 0)
                    {
                        taak.Voortgang = (double)waarde / max;
                        wachtrij.ZetVoortgang(vraag, taak.Voortgang.Value);
                    }

                    break;
                case "execution_error":
                    throw new InvalidOperationException(
                        $"ComfyUI: {data?["exception_message"]?.GetValue<string>()?.Trim() ?? "fout tijdens het rekenen"} "
                        + $"(blok {data?["node_type"]?.GetValue<string>()})");
                case "execution_interrupted":
                    throw new OperationCanceledException("Onderbroken in ComfyUI.");
            }
        }
    }

    private async Task<(ComfySjabloon Werkstroom, double Fps, IReadOnlyDictionary<string, string> Titels)> LeesSjabloonAsync(string naam, CancellationToken ct)
    {
        if (naam.Contains("..", StringComparison.Ordinal) || naam.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidOperationException($"Ongeldige naam voor een werkstroom: {naam}");
        }

        var pad = Path.Combine(WerkstroomMap, naam + ".json");
        if (!File.Exists(pad))
        {
            throw new InvalidOperationException($"Werkstroom '{naam}' bestaat niet (verwacht in {WerkstroomMap}).");
        }

        var geheel = JsonNode.Parse(await File.ReadAllTextAsync(pad, ct))?.AsObject()
                     ?? throw new InvalidOperationException($"Werkstroom '{naam}' is geen geldige JSON.");
        var meta = geheel["_jabasoft"]?.AsObject() ?? [];
        geheel.Remove("_jabasoft");
        var titels = geheel
            .Where(p => p.Value?["_meta"]?["title"] is not null)
            .ToDictionary(p => p.Key, p => p.Value!["_meta"]!["title"]!.GetValue<string>());
        return (new ComfySjabloon(geheel, meta), meta["fps"]?.GetValue<double>() ?? 16, titels);
    }

    /// <summary>
    /// De invoer voor de plekken {{naam}}: de standaardwaarden uit het sjabloon, daaroverheen wat de aanvrager meegaf.
    /// Afgeleid: frames uit seconden (4k+1 bij de fps van het sjabloon), een willekeurige seed, en het bronbeeld wordt
    /// eerst in ComfyUI gezet (upload), net als een eindbeeld - in het sjabloon komt dan de naam die ComfyUI eraan gaf.
    /// Heeft het sjabloon een tabel "kwaliteit" (naam -> waarden), dan vult de gekozen kwaliteit die waarden aan
    /// (stappen, guidance e.d.); los opgegeven waarden gaan voor. Een tussenstand (invoer "latent", een .latent-bestand
    /// uit een eerdere fase) wordt naar de invoermap van ComfyUI gekopieerd, waar LoadLatent hem zoekt.
    /// </summary>
    private async Task<Dictionary<string, JsonNode?>> InvoerAsync(HttpClient http, JsonObject meta,
        IReadOnlyDictionary<string, JsonElement>? opgegeven, double fps, CancellationToken ct)
    {
        var invoer = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sleutel, waarde) in meta["standaard"]?.AsObject() ?? [])
        {
            invoer[sleutel] = waarde?.DeepClone();
        }

        foreach (var (sleutel, waarde) in opgegeven ?? new Dictionary<string, JsonElement>())
        {
            invoer[sleutel] = JsonNode.Parse(waarde.GetRawText());
        }

        if (meta["kwaliteit"]?.AsObject() is { } kwaliteiten && invoer.TryGetValue("kwaliteit", out var kw) && kw?.GetValue<string>() is { } kwaliteit)
        {
            var waarden = kwaliteiten[kwaliteit]?.AsObject()
                          ?? throw new InvalidOperationException($"Onbekende kwaliteit '{kwaliteit}' (bekend: {string.Join(", ", kwaliteiten.Select(p => p.Key))}).");
            foreach (var (sleutel, waarde) in waarden)
            {
                if (opgegeven?.ContainsKey(sleutel) != true)
                {
                    invoer[sleutel] = waarde?.DeepClone();
                }
            }
        }

        if (invoer.TryGetValue("latent", out var lt) && lt?.GetValue<string>() is { Length: > 0 } latentPad)
        {
            if (!File.Exists(latentPad))
            {
                throw new InvalidOperationException($"Tussenstand niet gevonden: {latentPad}");
            }

            var naam = $"jabasoft_{Guid.NewGuid():N}.latent";
            File.Copy(latentPad, Path.Combine(Map, "input", naam));
            invoer["latent"] = naam;
        }

        if (!invoer.ContainsKey("frames") && invoer.TryGetValue("seconden", out var sec) && sec?.GetValue<double>() is { } seconden)
        {
            invoer["frames"] = ((int)Math.Round(seconden * fps) / 4 * 4) + 1;
        }

        // Tussenbeelden (RIFE): de video krijgt fps maal dat aantal beelden per seconde; 1 = geen tussenbeelden.
        if (invoer.TryGetValue("tussenbeelden", out var tb) && tb?.GetValue<double>() is { } maal)
        {
            invoer["tussenbeelden"] = Math.Clamp((int)maal, 1, 4);
            invoer.TryAdd("fps_uit", fps * Math.Clamp((int)maal, 1, 4));
        }

        if (!invoer.ContainsKey("seed"))
        {
            invoer["seed"] = Random.Shared.NextInt64(0, int.MaxValue);
        }

        foreach (var maat in new[] { "breedte", "hoogte" })
        {
            if (invoer.TryGetValue(maat, out var m) && m?.GetValue<double>() is { } getal)
            {
                invoer[maat] = (int)getal / 16 * 16; // Wan wil veelvouden van 16
            }
        }

        // Beelden (bronbeeld, en bij begin- en eindbeeld ook eindbeeld) eerst in ComfyUI zetten.
        foreach (var beeld in new[] { "bronbeeld", "eindbeeld" })
        {
            if (invoer.TryGetValue(beeld, out var b) && b?.GetValue<string>() is { Length: > 0 } pad)
            {
                invoer[beeld] = await UploadAsync(http, pad, ct);
            }
        }

        return invoer;
    }

    /// <summary>Vervangt elke tekst "{{naam}}" in de werkstroom door de invoer met die naam (als getal of tekst).</summary>
    private static void VulIn(JsonNode? knoop, IReadOnlyDictionary<string, JsonNode?> invoer)
    {
        switch (knoop)
        {
            case JsonObject obj:
                foreach (var sleutel in obj.Select(p => p.Key).ToList())
                {
                    if (Plek(obj[sleutel]) is { } naam)
                    {
                        obj[sleutel] = Waarde(naam, invoer);
                    }
                    else
                    {
                        VulIn(obj[sleutel], invoer);
                    }
                }

                break;
            case JsonArray lijst:
                for (var i = 0; i < lijst.Count; i++)
                {
                    if (Plek(lijst[i]) is { } naam)
                    {
                        lijst[i] = Waarde(naam, invoer);
                    }
                    else
                    {
                        VulIn(lijst[i], invoer);
                    }
                }

                break;
        }

        static string? Plek(JsonNode? waarde) =>
            waarde is JsonValue v && v.TryGetValue<string>(out var tekst) && tekst.StartsWith("{{", StringComparison.Ordinal)
            && tekst.EndsWith("}}", StringComparison.Ordinal)
                ? tekst[2..^2].Trim()
                : null;

        static JsonNode? Waarde(string naam, IReadOnlyDictionary<string, JsonNode?> invoer) =>
            invoer.TryGetValue(naam, out var waarde)
                ? waarde?.DeepClone()
                : throw new InvalidOperationException($"De werkstroom vraagt '{naam}', maar die is niet meegegeven.");
    }

    private static async Task<string> UploadAsync(HttpClient http, string pad, CancellationToken ct)
    {
        if (!File.Exists(pad))
        {
            throw new InvalidOperationException($"Beeld niet gevonden: {pad}");
        }

        using var formulier = new MultipartFormDataContent();
        var bestand = new ByteArrayContent(await File.ReadAllBytesAsync(pad, ct));
        bestand.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(pad).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png",
        });
        formulier.Add(bestand, "image", $"jabasoft_{Guid.NewGuid():N}{Path.GetExtension(pad)}");
        formulier.Add(new StringContent("true"), "overwrite");
        using var antwoord = await http.PostAsync(Adres + "/upload/image", formulier, ct);
        var tekst = await antwoord.Content.ReadAsStringAsync(ct);
        if (!antwoord.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"ComfyUI nam het bronbeeld niet aan: {Kort(tekst)}");
        }

        return JsonNode.Parse(tekst)?["name"]?.GetValue<string>() ?? throw new InvalidOperationException("ComfyUI gaf het bronbeeld geen naam.");
    }

    /// <summary>
    /// Haalt één opdracht uit de wachtrij van ComfyUI, of onderbreekt hem als hij al rekent. Alleen deze: werk dat in de
    /// werkplaats loopt of ervoor staat, blijft ongemoeid. Eerst uit de rij, dan onderbreken, zodat een opdracht die
    /// daartussen begint ook stopt.
    /// </summary>
    private async Task OnderbreekAsync(string promptId)
    {
        try
        {
            var http = httpClients.CreateClient("comfy");
            using var uitDeRij = await http.PostAsync(Adres + "/queue",
                Json(new JsonObject { ["delete"] = new JsonArray(promptId) }), CancellationToken.None);
            using var onderbroken = await http.PostAsync(Adres + "/interrupt",
                Json(new JsonObject { ["prompt_id"] = promptId }), CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Draait al niet meer.
        }

        static StringContent Json(JsonObject inhoud) => new(inhoud.ToJsonString(), Encoding.UTF8, "application/json");
    }

    private void RuimTakenOp()
    {
        foreach (var (id, taak) in _taken)
        {
            if (taak.Afgerond is { } klaar && DateTimeOffset.Now - klaar > TimeSpan.FromHours(2))
            {
                _taken.TryRemove(id, out _);
            }
        }
    }

    // ------------------------------------------------------------------ werkplaats

    /// <summary>
    /// Opent de werkplaats: wacht op de beurt (de kaart voor zich alleen), maakt de kaart vrij en start ComfyUI.
    /// Geeft terug wanneer ComfyUI klaarstaat (of een fout); de beurt blijft vastgehouden tot <see cref="SluitWerkplaats"/>.
    /// Wordt er al geopend, dan wacht deze aanvraag op dezelfde opening (een film en de gebruiker kunnen er tegelijk om
    /// vragen). Vraagt een tweede erom, dan is de werkplaats gedeeld.
    /// </summary>
    public async Task<(bool Gelukt, string Tekst)> OpenWerkplaatsAsync(CancellationToken ct)
    {
        TaskCompletionSource<string?> open;
        TaskCompletionSource sluiten;
        var eerste = false;
        lock (_slot)
        {
            if (WerkplaatsOpen)
            {
                _werkplaatsGedeeld = true;
                return (true, Adres);
            }

            if (_werkplaatsSluiten is { Task.IsCompleted: false } && _werkplaatsOpening is { } lopend)
            {
                _werkplaatsGedeeld = true;
                open = lopend;
                sluiten = _werkplaatsSluiten;
            }
            else
            {
                eerste = true;
                _werkplaatsGedeeld = false;
                sluiten = _werkplaatsSluiten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                open = _werkplaatsOpening = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        if (eerste)
        {
            BeheerWerkplaats(open, sluiten);
        }

        var uitkomst = await open.Task.WaitAsync(ct);
        return uitkomst is null ? (true, Adres) : (false, uitkomst);
    }

    /// <summary>
    /// De werkplaats op de achtergrond: in de wachtrij, ComfyUI starten, de beurt vasthouden tot <paramref name="sluiten"/>
    /// afgaat. <paramref name="open"/> krijgt null zodra hij klaarstaat, anders de foutmelding.
    /// </summary>
    private void BeheerWerkplaats(TaskCompletionSource<string?> open, TaskCompletionSource sluiten) =>
        _ = Task.Run(async () =>
        {
            var vraag = wachtrij.Aanmelden("Brug", "ComfyUI-werkplaats", "ComfyUI", "werkplaats", CancellationToken.None);
            string? fout = null;
            try
            {
                await gate.RunGatedAsync(
                    AiProvider.LmStudio,
                    settings.Current.LmStudio.Url,
                    null,
                    new Aanvrager(vraag.Applicatie, vraag.Id),
                    async () =>
                    {
                        await MaakKaartVrijAsync(vraag.Token);
                        if (await StartComfyAsync(vraag.Token) is { } startFout)
                        {
                            open.TrySetResult(startFout);
                            return 0;
                        }

                        _werkplaatsSinds = _laatsteActiviteit = DateTimeOffset.Now;
                        log.Add("broker", "ComfyUI-werkplaats geopend");
                        open.TrySetResult(null);
                        using var _ = vraag.Token.Register(() => sluiten.TrySetResult());
                        await sluiten.Task;

                        // Taken uit de Brug die nog in ComfyUI lopen, eerst laten afmaken.
                        while (Volatile.Read(ref _werkplaatsTaken) > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2));
                        }

                        return 0;
                    },
                    vraag.Token,
                    () => wachtrij.Begonnen(vraag));
            }
            catch (OperationCanceledException)
            {
                fout = AiWachtrij.IsGeannuleerd(vraag) ? null : "Afgebroken.";
                open.TrySetResult("De werkplaats is geannuleerd voor hij open was.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                fout = ex.Message;
                open.TrySetResult(ex.Message);
            }
            finally
            {
                _werkplaatsSinds = null;
                sluiten.TrySetResult();
                await StopComfyAsync();
                wachtrij.Afronden(vraag, fout);
                log.Add("broker", "ComfyUI-werkplaats gesloten");
            }
        }, CancellationToken.None);

    /// <summary>
    /// Sluit de werkplaats: ComfyUI stopt (als de broker hem startte) en de kaart is weer vrij voor de rest. Met
    /// <paramref name="alleenEigen"/> (een film die na afloop opruimt) blijft een gedeelde werkplaats open.
    /// </summary>
    public bool SluitWerkplaats(bool alleenEigen = false)
    {
        lock (_slot)
        {
            return !(alleenEigen && _werkplaatsGedeeld) && (_werkplaatsSluiten?.TrySetResult() ?? false);
        }
    }

    // ------------------------------------------------------------------ meekijken (vangnet)

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await KijkAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // Volgende ronde opnieuw.
            }

            await Task.Delay(Kijkinterval, stoppingToken);
        }
    }

    private async Task KijkAsync(CancellationToken ct)
    {
        if (!await DraaitAsync(ct))
        {
            _draaitBuitenom = false;
            return;
        }

        var werk = await WerkInComfyAsync(ct);
        if (WerkplaatsOpen)
        {
            if (werk > 0)
            {
                _laatsteActiviteit = DateTimeOffset.Now;
            }

            return;
        }

        // ComfyUI die de broker zelf startte voor een taak: dat is al geregeld.
        if (ZelfGestart || Volatile.Read(ref _lopendeTaken) > 0)
        {
            _draaitBuitenom = false;
            return;
        }

        _draaitBuitenom = true;
        if (werk > 0 && !_buitenomBezig)
        {
            _buitenomBezig = true;
            _ = Task.Run(() => HoudVastBuitenomAsync(ct), CancellationToken.None);
        }
    }

    /// <summary>Werk in een ComfyUI buiten de broker om: zolang dat loopt de beurt vasthouden.</summary>
    private async Task HoudVastBuitenomAsync(CancellationToken ct)
    {
        var vraag = wachtrij.Aanmelden("ComfyUI", "Buiten de Brug om", "ComfyUI", "video", ct);
        string? fout = null;
        try
        {
            log.Add("broker", "ComfyUI is buiten de Brug om bezig: taalmodelvragen wachten tot het klaar is");
            await gate.RunGatedAsync(
                AiProvider.LmStudio,
                settings.Current.LmStudio.Url,
                null,
                new Aanvrager(vraag.Applicatie, vraag.Id, NietUitstellen: true), // dat werk loopt al
                async () =>
                {
                    while (await DraaitAsync(vraag.Token) && await WerkInComfyAsync(vraag.Token) > 0)
                    {
                        _laatsteActiviteit = DateTimeOffset.Now;
                        await Task.Delay(Kijkinterval, vraag.Token);
                    }

                    return 0;
                },
                vraag.Token,
                () => wachtrij.Begonnen(vraag));
        }
        catch (OperationCanceledException)
        {
            fout = AiWachtrij.IsGeannuleerd(vraag) ? null : "Afgebroken.";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            fout = ex.Message;
        }
        finally
        {
            _buitenomBezig = false;
            wachtrij.Afronden(vraag, fout);
        }
    }

    // ------------------------------------------------------------------ proces en kaart

    private async Task<bool> DraaitAsync(CancellationToken ct)
    {
        try
        {
            using var korte = CancellationTokenSource.CreateLinkedTokenSource(ct);
            korte.CancelAfter(TimeSpan.FromSeconds(3));
            using var antwoord = await httpClients.CreateClient("comfy").GetAsync(Adres + "/system_stats", korte.Token);
            return antwoord.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>Hoeveel opdrachten er in ComfyUI lopen of wachten.</summary>
    private async Task<int> WerkInComfyAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await httpClients.CreateClient("comfy").GetStringAsync(Adres + "/queue", ct));
        return doc.RootElement.GetProperty("queue_running").GetArrayLength() + doc.RootElement.GetProperty("queue_pending").GetArrayLength();
    }

    /// <summary>De kaart vrij voor ComfyUI: alle modellen uit LM Studio, de beeldservice van ImageFunn ontladen (die stopt dan zelf).</summary>
    private async Task MaakKaartVrijAsync(CancellationToken ct)
    {
        await LmStudioContext.OntlaadAllesAsync(ct);
        try
        {
            using var _ = await httpClients.CreateClient("beeld").PostAsync(BeeldServiceUrl + "/ontladen", null, ct);
            await Task.Delay(TimeSpan.FromSeconds(2), ct); // het proces even de tijd geven om te stoppen
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Draait niet: dan houdt hij de kaart ook niet vast.
        }
    }

    /// <summary>Start ComfyUI als hij nog niet draait (python main.py in de eigen venv, uitvoer naar jabasoft\comfyui.log).</summary>
    private async Task<string?> StartComfyAsync(CancellationToken ct)
    {
        if (await DraaitAsync(ct))
        {
            return null;
        }

        var python = Path.Combine(Map, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python))
        {
            return $"ComfyUI is niet gevonden ({python}).";
        }

        var logPad = Path.Combine(Map, "jabasoft", "comfyui.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPad)!);
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /s /c \"\"{python}\" -u main.py --listen 127.0.0.1 --port 8188 >> \"{logPad}\" 2>&1\"",
            WorkingDirectory = Map,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        lock (_slot)
        {
            _proces = Process.Start(startInfo);
        }

        log.Add("broker", "ComfyUI gestart");
        var klok = Stopwatch.StartNew();
        while (klok.Elapsed < MaxOpstartTijd)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            if (await DraaitAsync(ct))
            {
                return null;
            }

            if (_proces is { HasExited: true })
            {
                return $"ComfyUI stopte meteen weer. Kijk in {logPad}.";
            }
        }

        await StopComfyAsync();
        return $"ComfyUI startte niet binnen {MaxOpstartTijd.TotalMinutes:0} minuten. Kijk in {logPad}.";
    }

    /// <summary>
    /// Stopt ComfyUI als de broker hem gestart heeft (met alles eronder: cmd en python). Een ComfyUI die buiten de
    /// broker om draait, blijft staan.
    /// </summary>
    private async Task StopComfyAsync()
    {
        Process? proces;
        lock (_slot)
        {
            proces = _proces;
            _proces = null;
        }

        if (proces is null)
        {
            return;
        }

        try
        {
            if (!proces.HasExited)
            {
                proces.Kill(entireProcessTree: true);
                await proces.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
                log.Add("broker", "ComfyUI gestopt: de kaart is weer vrij");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            log.Add("broker", $"ComfyUI stoppen lukte niet helemaal: {ex.Message}");
        }
        finally
        {
            proces.Dispose();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        SluitWerkplaats();
        await StopComfyAsync();
        await base.StopAsync(cancellationToken);
    }

    private static string Kort(string tekst) => tekst.Length > 600 ? tekst[..600] + "…" : tekst.Trim();

    private sealed record ComfySjabloon(JsonObject Prompt, JsonObject Meta);
}

/// <summary>Een taak voor ComfyUI: welke werkstroom, en de invoer voor zijn plekken ({{prompt}}, {{bronbeeld}}, …).</summary>
internal sealed record ComfyTaakVerzoek(
    string Werkstroom,
    Dictionary<string, JsonElement>? Invoer,
    string? Applicatie = null,
    string? Onderdeel = null);

/// <summary>Eén werkstroom binnen <see cref="ComfyBeheer.ReeksAsync"/>; de tweede parameter krijgt tussendoor de stand.</summary>
internal delegate Task<ComfyTaak> ComfyStap(ComfyTaakVerzoek verzoek, Action<ComfyTaak> stand);

/// <summary>Hoe het met ComfyUI staat, voor de Brug (Health, Instellingen, de werkplaatsknop).</summary>
internal sealed record ComfyStatus(
    bool Draait,
    bool GestartDoorBroker,
    bool WerkplaatsOpen,
    DateTimeOffset? WerkplaatsSinds,
    DateTimeOffset? LaatsteActiviteit,
    bool BuitenomBezig,
    bool DraaitBuitenom,
    int LopendeTaken,
    string Adres,
    string Map);

/// <summary>Eén taak en hoe hij ervoor staat; de aanvrager vraagt hem op met GET /api/comfy/taak/{id}.</summary>
internal sealed class ComfyTaak(string id, string werkstroom)
{
    public string Id { get; } = id;
    public string Werkstroom { get; } = werkstroom;
    public string Status { get; private set; } = "wachtend";
    public string Stand { get; set; } = "Wacht op de videokaart";
    public double? Voortgang { get; set; }
    public List<string> Bestanden { get; } = [];
    public string? Fout { get; private set; }
    public long? WachtrijId { get; set; }
    public string? PromptId { get; set; }
    public DateTimeOffset Aangemeld { get; } = DateTimeOffset.Now;
    public DateTimeOffset? Gestart { get; private set; }
    public DateTimeOffset? Afgerond { get; private set; }

    public void Begonnen()
    {
        Status = "bezig";
        Stand = "ComfyUI starten";
        Gestart = DateTimeOffset.Now;
    }

    public void Klaar()
    {
        Status = "klaar";
        Stand = "Klaar";
        Voortgang = 1;
        Afgerond = DateTimeOffset.Now;
    }

    public void Mislukt(string fout, bool geannuleerd = false)
    {
        Status = geannuleerd ? "geannuleerd" : "mislukt";
        Stand = geannuleerd ? "Geannuleerd" : "Mislukt";
        Fout = fout;
        Afgerond = DateTimeOffset.Now;
    }
}
