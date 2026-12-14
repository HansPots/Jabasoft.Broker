using System.Collections.Concurrent;
using System.Text.Json;
using Jabasoft.Base.AiBroker;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// Een beurt op de videokaart voor een beeldopdracht van de Brug. De Brug beheert de beeldservice zelf (starten,
/// uitvoermap, model); de broker bepaalt wanneer hij aan de slag mag:
/// <list type="number">
/// <item>POST /api/beurt — { applicatie, onderdeel, model }: in de wachtrij. De Brug vraagt de stand op tot hij "bezig" is;
/// de broker heeft dan de taalmodellen uit het geheugen gehaald.</item>
/// <item>POST /api/beurt/{id}/opdracht — { jobId }: de opdracht staat bij de beeldservice. De broker volgt hem zelf
/// (voortgang in Nu bezig, annuleren stopt hem) en geeft de beurt terug als hij af is, ook als de Brug dan dicht is.
/// Een film geeft de kaart eerder terug ("kaart_vrij"): na de sleutelbeelden animeert hij via ComfyUI, en daarvoor
/// heeft de broker de kaart nodig.</item>
/// <item>POST /api/beurt/{id}/klaar — toch niet gestart (mislukt of gestopt): beurt terug.</item>
/// </list>
/// Vraagt niemand de stand meer op terwijl een beurt wacht, dan vervalt hij; komt er na de beurt geen opdracht, ook.
/// </summary>
internal sealed class BeeldBeurten(
    IHttpClientFactory httpClients,
    AiSettingsStore settings,
    RequestGate gate,
    AiWachtrij wachtrij,
    BeeldKaart kaart,
    ActivityLog log)
{
    private static readonly TimeSpan Kijkinterval = TimeSpan.FromSeconds(2);

    /// <summary>Zo lang mag het starten van de beeldservice en het plaatsen van de opdracht duren.</summary>
    private static readonly TimeSpan MaxStartTijd = TimeSpan.FromMinutes(6);

    private static readonly TimeSpan MaxStilte = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxStopTijd = TimeSpan.FromSeconds(90);

    private readonly ConcurrentDictionary<string, BeeldBeurt> _beurten = new();

    public BeeldBeurt Vraag(BeurtVerzoek verzoek)
    {
        RuimOp();
        var vraag = wachtrij.Aanmelden(
            verzoek.Applicatie ?? "Brug",
            verzoek.Onderdeel ?? "Beeld",
            string.IsNullOrWhiteSpace(verzoek.Model) ? "beeldmodel" : verzoek.Model,
            "beeld",
            CancellationToken.None);
        var beurt = new BeeldBeurt(Guid.NewGuid().ToString("N"), vraag.Id);
        _beurten[beurt.Id] = beurt;
        _ = Task.Run(() => VoerUitAsync(beurt, vraag));
        _ = Task.Run(() => BewaakWachtenAsync(beurt));
        return beurt;
    }

    /// <summary>De stand, met de plek in de wachtrij. Vragen houdt een wachtende beurt in leven.</summary>
    public BeurtStand? Stand(string id)
    {
        if (!_beurten.TryGetValue(id, out var beurt))
        {
            return null;
        }

        beurt.LaatstGevraagd = DateTimeOffset.Now;
        var plek = wachtrij.Lijst().FirstOrDefault(v => v.Id == beurt.WachtrijId)?.Plek ?? 0;
        return new BeurtStand(beurt.Id, beurt.Status, beurt.WachtrijId, plek, beurt.Fout);
    }

    public bool Opdracht(string id, string jobId) =>
        _beurten.TryGetValue(id, out var beurt) && beurt.Status == "bezig" && beurt.Opdracht.TrySetResult(jobId);

    public bool Klaar(string id)
    {
        if (!_beurten.TryGetValue(id, out var beurt))
        {
            return false;
        }

        if (beurt.Status == "wachtend")
        {
            wachtrij.Annuleer(beurt.WachtrijId);
        }
        else
        {
            beurt.Opdracht.TrySetResult(null);
        }

        return true;
    }

    private async Task VoerUitAsync(BeeldBeurt beurt, AiWachtrij.Vraag vraag)
    {
        string? fout = "Afgebroken.";
        string? jobId = null;
        var heeftService = false;
        var loopteNog = false;
        var afgerond = false;
        try
        {
            await gate.RunGatedAsync(
                AiProvider.LmStudio,
                settings.Current.LmStudio.Url,
                null, // de kaart voor zich alleen
                new Aanvrager(vraag.Applicatie, vraag.Id, kaart.Service), // met de beeldservice erbij, zie BeeldKaart
                async () =>
                {
                    await LmStudioContext.OntlaadAllesAsync(vraag.Token);
                    beurt.Status = "bezig";
                    try
                    {
                        jobId = await beurt.Opdracht.Task.WaitAsync(MaxStartTijd, vraag.Token);
                    }
                    catch (TimeoutException)
                    {
                        throw new InvalidOperationException($"Na {MaxStartTijd.TotalMinutes:0} minuten stond er nog geen opdracht bij de beeldservice.");
                    }

                    if (jobId is null)
                    {
                        throw new InvalidOperationException("De opdracht is niet gestart.");
                    }

                    kaart.KanGeladenZijn();
                    try
                    {
                        loopteNog = await VolgAsync(jobId, vraag, totHetEind: false, vraag.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Pas de beurt teruggeven als de service echt gestopt is: tot dan rekent hij op de kaart.
                        await StopAsync(jobId);
                        throw;
                    }

                    return 0;
                },
                vraag.Token,
                () =>
                {
                    heeftService = true;
                    wachtrij.Begonnen(vraag);
                });

            fout = null;
            if (loopteNog && jobId is not null)
            {
                // Een film die via ComfyUI verdergaat: uit de wachtrij, maar de service is nog bezet.
                wachtrij.Afronden(vraag, null);
                afgerond = true;
                beurt.Afronden(null);
                await VolgAsync(jobId, null, totHetEind: true, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (AiWachtrij.IsGeannuleerd(vraag))
        {
            fout = "Geannuleerd.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            fout = ex.Message;
            log.Add("broker", $"Beeldopdracht: {ex.Message}");
        }
        finally
        {
            if (heeftService)
            {
                kaart.Service.Release();
            }

            if (!afgerond)
            {
                beurt.Afronden(fout);
                wachtrij.Afronden(vraag, fout);
            }
        }
    }

    /// <summary>
    /// Volgt de opdracht bij de beeldservice. True als hij nog loopt maar de kaart vrijgegeven heeft (alleen zonder
    /// <paramref name="totHetEind"/>), false als hij klaar is. Gooit een fout als hij mislukt of de service wegvalt.
    /// </summary>
    private async Task<bool> VolgAsync(string jobId, AiWachtrij.Vraag? vraag, bool totHetEind, CancellationToken ct)
    {
        var gemist = 0;
        while (true)
        {
            await Task.Delay(Kijkinterval, ct);
            JobStand stand;
            try
            {
                stand = await LeesAsync(jobId, ct);
                gemist = 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (++gemist >= 3)
                {
                    throw new InvalidOperationException("De beeldservice is tijdens de opdracht gestopt.");
                }

                continue;
            }

            switch (stand.Status)
            {
                case "klaar":
                    return false;
                case "mislukt":
                    throw new InvalidOperationException(stand.Fout ?? "De beeldopdracht is mislukt.");
            }

            if (vraag is not null)
            {
                wachtrij.ZetVoortgang(vraag, stand.Voortgang);
            }

            if (stand.KaartVrij && !totHetEind)
            {
                return true;
            }
        }
    }

    private async Task<JobStand> LeesAsync(string jobId, CancellationToken ct)
    {
        var http = httpClients.CreateClient("beeld");
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{BeeldKaart.ServiceUrl}/jobs/{Uri.EscapeDataString(jobId)}", ct));
        var wortel = doc.RootElement;
        return new JobStand(
            wortel.GetProperty("status").GetString() ?? "",
            wortel.TryGetProperty("voortgang", out var v) && v.TryGetDouble(out var deel) ? deel : 0,
            wortel.TryGetProperty("kaart_vrij", out var k) && k.ValueKind == JsonValueKind.True,
            wortel.TryGetProperty("foutmelding", out var f) ? f.GetString() : null);
    }

    /// <summary>Vraagt de service de opdracht te stoppen (na de huidige stap) en wacht daarop.</summary>
    private async Task StopAsync(string jobId)
    {
        try
        {
            using var tijd = new CancellationTokenSource(MaxStopTijd);
            using var antwoord = await httpClients.CreateClient("beeld")
                .PostAsync($"{BeeldKaart.ServiceUrl}/jobs/{Uri.EscapeDataString(jobId)}/stop", null, tijd.Token);
            while ((await LeesAsync(jobId, tijd.Token)).Status is "wachtend" or "bezig")
            {
                await Task.Delay(Kijkinterval, tijd.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            // Service weg of te traag: de beurt toch teruggeven.
        }
    }

    private async Task BewaakWachtenAsync(BeeldBeurt beurt)
    {
        while (beurt.Status == "wachtend")
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (beurt.Status == "wachtend" && DateTimeOffset.Now - beurt.LaatstGevraagd > MaxStilte)
            {
                log.Add("broker", "Wachtende beeldopdracht vervallen: de aanvrager vraagt er niet meer naar");
                wachtrij.Annuleer(beurt.WachtrijId);
                return;
            }
        }
    }

    private void RuimOp()
    {
        foreach (var (id, beurt) in _beurten)
        {
            if (beurt.Afgerond is { } klaar && DateTimeOffset.Now - klaar > TimeSpan.FromMinutes(10))
            {
                _beurten.TryRemove(id, out _);
            }
        }
    }

    private sealed record JobStand(string Status, double Voortgang, bool KaartVrij, string? Fout);
}

/// <summary>Een aanvraag voor een beurt: wie, voor welk scherm, met welk beeldmodel.</summary>
internal sealed record BeurtVerzoek(string? Applicatie = null, string? Onderdeel = null, string? Model = null);

/// <summary>De opdracht die bij een beurt hoort: het job-id van de beeldservice.</summary>
internal sealed record BeurtOpdracht(string JobId);

/// <summary>Hoe een beurt ervoor staat: "wachtend" (met plek), "bezig" of "afgelopen".</summary>
internal sealed record BeurtStand(string Id, string Status, long WachtrijId, int Plek, string? Fout);

/// <summary>Eén beurt in de boekhouding van <see cref="BeeldBeurten"/>.</summary>
internal sealed class BeeldBeurt(string id, long wachtrijId)
{
    public string Id { get; } = id;
    public long WachtrijId { get; } = wachtrijId;
    public string Status { get; set; } = "wachtend";
    public string? Fout { get; private set; }
    public DateTimeOffset LaatstGevraagd { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? Afgerond { get; private set; }

    /// <summary>Het job-id zodra de aanvrager het meldt; null als hij van de beurt afziet.</summary>
    public TaskCompletionSource<string?> Opdracht { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Afronden(string? fout)
    {
        Fout = fout;
        Status = "afgelopen";
        Afgerond = DateTimeOffset.Now;
    }
}
