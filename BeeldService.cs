using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// De beeldservice van ImageFunn (ImageFunn.Image\service.py op 127.0.0.1:5330), zoals de broker hem voor de
/// beeldwachtrij beheert: starten met de uitvoermap van de Brug (zodat alles in de galerij komt), opnieuw starten bij
/// oude code of een ander beeldmodel, een opdracht plaatsen en volgen.
/// </summary>
internal sealed class BeeldService(
    IHttpClientFactory httpClients,
    IConfiguration configuration,
    IWebHostEnvironment omgeving,
    ActivityLog log)
{
    private static readonly TimeSpan MaxOpstartTijd = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan MaxTekenTijd = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Kijkinterval = TimeSpan.FromSeconds(1);

    /// <summary>Na zoveel seconden stilstand stopt de service (voorkeur uit de Brug); negatief = de standaard van de service.</summary>
    public int OntlaadNa { get; set; } = -1;

    private HttpClient Http => httpClients.CreateClient("beeld");

    /// <summary>De map met service.py en .venv - standaard naast deze repo; te wijzigen met ImageFunn:ServiceMap.</summary>
    private string ServiceMap => configuration["ImageFunn:ServiceMap"] is { Length: > 0 } eigen
        ? eigen
        : Path.GetFullPath(Path.Combine(omgeving.ContentRootPath, "..", "JabaSoft.ImageFunn", "ImageFunn.Image"));

    /// <summary>De gegevensmap van de Brug, op dezelfde manier bepaald als de Brug dat doet (Gegevensmap).</summary>
    private static string GegevensMap()
    {
        var wijzer = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jabasoft", "Brug", "gegevensmap.txt");
        try
        {
            if (File.Exists(wijzer) && File.ReadAllText(wijzer).Trim() is { Length: > 0 } map)
            {
                return map;
            }
        }
        catch (IOException)
        {
            // Dan de standaard.
        }

        return @"C:\Ai\JabasoftDeBrug";
    }

    private static string UitvoerMap => Path.Combine(GegevensMap(), "ImageFunn", "uitvoer");

    /// <summary>
    /// Zet een video uit ComfyUI als gewone opdracht in de uitvoermap (map met video en meta.json), zodat hij in de
    /// galerij "Eerder gemaakt" van ImageFunn staat. Zelfde velden als de Brug schrijft. Geeft het pad van de video.
    /// </summary>
    public string ZetVideoInGalerij(string mp4, BeeldOpdrachtRegel opdracht, string? bron, int frames)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var map = Path.Combine(UitvoerMap, id);
        Directory.CreateDirectory(map);
        var bestand = Path.Combine(map, "video.mp4");
        File.Copy(mp4, bestand, overwrite: true);
        var meta = new Dictionary<string, object?>
        {
            ["job_id"] = id,
            ["prompt"] = opdracht.Prompt,
            ["gemaakt_op"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["status"] = "klaar",
            ["stap"] = "Klaar",
            ["voortgang"] = 1.0,
            ["bestand"] = bestand,
            ["breedte"] = opdracht.Breedte,
            ["hoogte"] = opdracht.Hoogte,
            ["stappen"] = null,
            ["soort"] = "video",
            ["bron_beeld"] = bron,
            ["frames"] = frames,
            ["videomodel"] = opdracht.Model,
            ["kwaliteit"] = opdracht.Details.Kwaliteit,
            ["beeldmodel"] = "",
            ["seed"] = opdracht.Seed,
            ["scenes"] = Array.Empty<object>(),
            ["modus"] = "sleutelbeelden",
            ["overgang"] = "zacht",
            ["stijl"] = "",
            ["cast"] = Array.Empty<object>(),
            ["fase"] = "",
            ["foutmelding"] = null,
        };
        File.WriteAllText(Path.Combine(map, "meta.json"), JsonSerializer.Serialize(meta));
        return bestand;
    }

    /// <summary>
    /// Zorgt dat de service draait, met de code van nu, de uitvoermap van de Brug en het gevraagde model: een ander
    /// geladen model laat hij eerst los (het proces stopt daarbij), anders stapelt het werkgeheugen op.
    /// </summary>
    public async Task KlaarZettenAsync(string model, CancellationToken ct)
    {
        var uitvoer = UitvoerMap;
        var gezond = await GezondheidAsync(ct);
        if (gezond is { } g)
        {
            var verouderd = g.Versie != CodeVersie() || !ZelfdeMap(g.Uitvoer, uitvoer);
            // Zonder modelkeuze gebruikt de service zijn standaardmodel; ook dat kan een ander zijn dan er geladen is.
            var gevraagd = model.Length > 0 ? model : g.Standaard;
            var anderModel = g.ModelGeladen && g.BeeldModel != gevraagd;
            if (!verouderd && !anderModel)
            {
                return;
            }

            await StopServiceAsync(verouderd, ct);
            if (await GezondheidAsync(ct) is not null)
            {
                return; // hij wil niet stoppen (er loopt iets): dan maar met deze
            }
        }

        await StartAsync(uitvoer, ct);
    }

    /// <summary>Plaatst een beeldopdracht en geeft het job-id terug.</summary>
    public async Task<string> PlaatsAsync(BeeldOpdrachtRegel opdracht, CancellationToken ct)
    {
        using var antwoord = await Http.PostAsJsonAsync(
            BeeldKaart.ServiceUrl + "/jobs",
            new
            {
                prompt = opdracht.Prompt,
                negatief = opdracht.Negatief,
                soort = "beeld",
                breedte = opdracht.Breedte,
                hoogte = opdracht.Hoogte,
                seed = opdracht.Seed,
                beeldmodel = opdracht.Model,
            },
            ct);
        var tekst = await antwoord.Content.ReadAsStringAsync(ct);
        if (!antwoord.IsSuccessStatusCode)
        {
            throw new BeeldOpdrachtMislukt("De beeldservice weigerde de opdracht: " + tekst.Trim());
        }

        using var doc = JsonDocument.Parse(tekst);
        return doc.RootElement.GetProperty("job_id").GetString()
            ?? throw new InvalidOperationException("De beeldservice gaf geen job-id terug.");
    }

    /// <summary>Volgt de opdracht tot hij klaar is en geeft het pad van het beeld terug. Bij annuleren stopt de opdracht.</summary>
    public async Task<(string Bestand, int? Seed)> VolgAsync(string jobId, Action<string, double> stand, CancellationToken ct)
    {
        var klok = Stopwatch.StartNew();
        var gemist = 0;
        try
        {
            while (klok.Elapsed < MaxTekenTijd)
            {
                await Task.Delay(Kijkinterval, ct);
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(await Http.GetStringAsync($"{BeeldKaart.ServiceUrl}/jobs/{jobId}", ct));
                    gemist = 0;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is TaskCanceledException && !ct.IsCancellationRequested)
                {
                    if (++gemist >= 3)
                    {
                        throw new InvalidOperationException("De beeldservice is tijdens de opdracht gestopt, waarschijnlijk doordat het geheugen vol raakte.");
                    }

                    continue;
                }

                using (doc)
                {
                    var wortel = doc.RootElement;
                    switch (wortel.GetProperty("status").GetString())
                    {
                        case "klaar":
                            var bestand = Tekst(wortel, "bestand")
                                ?? throw new BeeldOpdrachtMislukt("De beeldservice was klaar maar gaf geen bestand terug.");
                            return (bestand, wortel.TryGetProperty("seed", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null);
                        case "mislukt":
                            throw new BeeldOpdrachtMislukt(Tekst(wortel, "foutmelding") ?? "Het tekenen is mislukt.");
                    }

                    var voortgang = wortel.TryGetProperty("voortgang", out var v) && v.TryGetDouble(out var deel) ? deel : 0;
                    stand(Tekst(wortel, "stap") ?? "", voortgang);
                }
            }

            throw new BeeldOpdrachtMislukt($"Het tekenen duurde langer dan {MaxTekenTijd.TotalMinutes:0} minuten en is opgegeven.");
        }
        catch (OperationCanceledException)
        {
            // De kaart pas teruggeven als de service echt gestopt is.
            await StopOpdrachtAsync(jobId);
            throw;
        }
    }

    private async Task StopOpdrachtAsync(string jobId)
    {
        try
        {
            using var tijd = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var antwoord = await Http.PostAsync($"{BeeldKaart.ServiceUrl}/jobs/{jobId}/stop", null, tijd.Token);
            while (true)
            {
                using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{BeeldKaart.ServiceUrl}/jobs/{jobId}", tijd.Token));
                if (doc.RootElement.GetProperty("status").GetString() is not ("wachtend" or "bezig"))
                {
                    return;
                }

                await Task.Delay(Kijkinterval, tijd.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            // Service weg of te traag.
        }
    }

    private sealed record Gezondheid(long? Versie, string? Uitvoer, bool ModelGeladen, string? BeeldModel, string? Standaard);

    private async Task<Gezondheid?> GezondheidAsync(CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(BeeldKaart.ServiceUrl + "/health", ct));
            var wortel = doc.RootElement;
            return new Gezondheid(
                wortel.TryGetProperty("versie", out var v) && v.TryGetInt64(out var getal) ? getal : null,
                Tekst(wortel, "uitvoer"),
                wortel.TryGetProperty("model_geladen", out var m) && m.ValueKind == JsonValueKind.True,
                Tekst(wortel, "beeld_model"),
                Tekst(wortel, "model"));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string? Tekst(JsonElement wortel, string naam) =>
        wortel.TryGetProperty(naam, out var waarde) && waarde.ValueKind == JsonValueKind.String ? waarde.GetString() : null;

    private async Task StopServiceAsync(bool afdwingen, CancellationToken ct)
    {
        try
        {
            using var _ = await Http.PostAsync(BeeldKaart.ServiceUrl + "/ontladen", null, ct);
        }
        catch (HttpRequestException)
        {
            return; // draait al niet meer
        }

        for (var i = 0; i < 20 && await GezondheidAsync(ct) is not null; i++)
        {
            await Task.Delay(250, ct);
        }

        // Zonder geladen model stopt /ontladen het proces niet; bij oude code of een andere uitvoermap moet het wel weg.
        if (afdwingen && await GezondheidAsync(ct) is not null)
        {
            StopPoort(5330);
            await Task.Delay(500, ct);
        }
    }

    private static void StopPoort(int poort)
    {
        try
        {
            using var netstat = Process.Start(new ProcessStartInfo
            {
                FileName = "netstat.exe",
                Arguments = "-ano -p tcp",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            var uitvoer = netstat?.StandardOutput.ReadToEnd() ?? "";
            netstat?.WaitForExit(5000);
            foreach (var deel in uitvoer.Split('\n').Select(r => r.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            {
                if (deel.Length >= 5 && deel[1].EndsWith($":{poort}", StringComparison.Ordinal) && deel[3] == "LISTENING"
                    && int.TryParse(deel[4], out var pid) && pid > 0)
                {
                    using var proces = Process.GetProcessById(pid);
                    proces.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            // Al weg of geen rechten.
        }
    }

    private async Task StartAsync(string uitvoer, CancellationToken ct)
    {
        var map = ServiceMap;
        var python = Path.Combine(map, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python))
        {
            throw new InvalidOperationException($"De beeldservice van ImageFunn is niet gevonden ({python}).");
        }

        Directory.CreateDirectory(uitvoer);
        var logPad = Path.Combine(Path.GetDirectoryName(uitvoer)!, "service.log");
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /s /c \"\"{python}\" -m uvicorn service:app --host 127.0.0.1 --port 5330 >> \"{logPad}\" 2>&1\"",
            WorkingDirectory = map,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["IMAGEFUNN_UITVOER"] = uitvoer;
        if (OntlaadNa >= 0)
        {
            startInfo.Environment["IMAGEFUNN_ONTLAAD_NA"] = OntlaadNa.ToString(CultureInfo.InvariantCulture);
        }

        Process.Start(startInfo)?.Dispose();
        log.Add("broker", "Beeldservice gestart");

        var klok = Stopwatch.StartNew();
        while (klok.Elapsed < MaxOpstartTijd)
        {
            await Task.Delay(500, ct);
            if (await GezondheidAsync(ct) is not null)
            {
                return;
            }
        }

        throw new InvalidOperationException($"De beeldservice startte niet binnen {MaxOpstartTijd.TotalMinutes:0} minuten. Kijk in {logPad}.");
    }

    /// <summary>De versie van de code op schijf, zoals service.py hem in /health meldt.</summary>
    private long CodeVersie()
    {
        var bestanden = new[] { "service.py", "videomodellen.py", "service_modellen.py", "vergroten.py", "comfy_via_broker.py" }
            .Select(n => Path.Combine(ServiceMap, n)).Where(File.Exists).ToList();
        return bestanden.Count == 0 ? -1 : new DateTimeOffset(bestanden.Max(File.GetLastWriteTimeUtc)).ToUnixTimeSeconds();
    }

    private static bool ZelfdeMap(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Een fout van de opdracht zelf (de service meldt hem): de wachtrij gaat gewoon door.</summary>
internal sealed class BeeldOpdrachtMislukt(string melding) : Exception(melding);
