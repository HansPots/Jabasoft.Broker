using System.Diagnostics;
using System.Text.Json;

namespace Jabasoft.Broker;

/// <summary>
/// LM Studio legt de context vast op het moment dat een model geladen wordt (anders dan Ollama, waar je hem per
/// aanvraag meegeeft). Een model dat LM Studio zelf laadt krijgt zijn eigen standaard, bij Qwen3-14B 32.768 tokens,
/// en dat is ongeveer 5 GB videogeheugen voor een venster dat meestal bijna leeg blijft.
///
/// Daarom laden we het model zelf, met de context die deze aanvraag nodig heeft (zie OllamaDefaults.BeginContext),
/// via LM Studio's opdrachtregelprogramma `lms`. Dat doet alleen iets als `lms` er is; zonder laat de broker
/// alles aan LM Studio over, zoals voorheen.
///
/// Een model dat iemand zelf in LM Studio geladen heeft (herkenbaar aan het ontbreken van een automatische
/// ontlaadtijd) wordt niet kleiner herladen; wel groter als zijn context te klein is voor de aanvraag.
///
/// Eén groot model tegelijk: bij elke vraag gaan ALLE andere chat-, code- en beeldmodellen uit het geheugen, ook
/// die zonder ontlaadtijd (handmatig of door een programma buiten de broker om geladen - LM Studio geeft die geen
/// ontlaadtijd, en dan bleven ze naast het nieuwe model in het videogeheugen staan). Twee modellen van 6-9 GB passen niet samen in 12 GB
/// videogeheugen, en dan mislukt het laden van de tweede. Laden en herladen mag alleen een vraag die er alleen op
/// zit (RequestGate.ProbeerHerlaadrecht), dus er staat op dat moment niets op die modellen te wachten. Lopen er al
/// vragen op hetzelfde model, dan moet het model passen zoals het staat. Embeddingmodellen zijn klein en blijven staan.
/// </summary>
internal static class LmStudioContext
{
    /// <summary>Hoelang een door ons geladen model blijft staan zonder gebruik. Gelijk aan wat Ollama doet (5 minuten).</summary>
    private const int OntlaadNaSeconden = 300;

    private static readonly TimeSpan LmsTijdlimiet = TimeSpan.FromMinutes(3);

    /// <summary>Eén tegelijk: twee aanvragen die tegelijk hetzelfde model herladen komen elkaar in de weg.</summary>
    private static readonly SemaphoreSlim Slot = new(1, 1);

    private static readonly string? Lms = ZoekLms();

    private sealed record Geladen(string Identifier, int Context, bool Handmatig);

    /// <summary>
    /// Per model de context waarmee het het liefst geladen wordt: de grootste die op deze machine nog in het
    /// videogeheugen past (zie LmStudio:VasteContext in appsettings.json). Een model dat hier niet staat krijgt
    /// gewoon de context die de aanvraag nodig heeft.
    /// </summary>
    private static IReadOnlyDictionary<string, int> _vasteContext = new Dictionary<string, int>();

    public static void ZetVasteContext(IConfiguration sectie) =>
        _vasteContext = sectie.GetChildren().ToDictionary(
            regel => regel.Key,
            regel => int.TryParse(regel.Value, out var context) ? context : 0,
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Zorgt dat het model geladen staat met minstens deze context. Beheerd = true als dat is geregeld (of al zo was),
    /// false als we er niets aan kunnen doen; de aanroeper gaat dan gewoon door zonder opnieuw te proberen.
    /// Fout is gevuld als `lms` het model probeerde te laden en dat mislukte - dan heeft doorgaan geen zin, LM Studio
    /// loopt er zelf net zo goed op vast, en wordt het anders een leeg antwoord zonder uitleg.
    /// </summary>
    public static async Task<(bool Beheerd, string? Fout)> ZorgVoorAsync(string model, int context, CancellationToken cancellationToken)
    {
        if (Lms is null)
        {
            return (false, null);
        }

        await Slot.WaitAsync(cancellationToken);
        try
        {
            // Lopen er nog andere vragen op dit model, dan mag er niets herladen worden: dan moet het passen zoals
            // het staat, of wacht deze vraag tot hij alleen is (zie RequestGate). Te groot geladen is dan prima.
            using var herlaadrecht = RequestGate.ProbeerHerlaadrecht(model);
            var geladen = await ZoekGeladenAsync(model, cancellationToken);

            if (herlaadrecht is null)
            {
                return geladen is not null && geladen.Context >= context
                    ? (true, null)
                    : throw new RequestGate.AlleenNodigException();
            }

            var vast = _vasteContext.GetValueOrDefault(model);

            if (geladen is not null && Past(geladen, context, vast))
            {
                // Het model staat goed, maar er kan nog een ander naast staan (bijvoorbeeld door een programma
                // buiten de broker om geladen): ook dan dat andere eruit.
                foreach (var ander in await AndereGroteModellenAsync(model, cancellationToken))
                {
                    await VoerUitAsync($"unload \"{ander}\"", cancellationToken);
                }

                return (true, null);
            }

            if (geladen is not null)
            {
                await VoerUitAsync($"unload \"{geladen.Identifier}\"", cancellationToken);
            }

            foreach (var ander in await AndereGroteModellenAsync(model, cancellationToken))
            {
                await VoerUitAsync($"unload \"{ander}\"", cancellationToken);
            }

            // Ook wat de broker in Ollama geladen had (na een wissel van chatserver): dat zit anders nog in het
            // videogeheugen tot Ollama het na 5 minuten zelf opruimt.
            await OllamaContext.OntlaadOnzeAsync(cancellationToken);

            // Eerst de vaste (grotere) context van dit model. Lukt dat niet, bijvoorbeeld omdat een ander programma
            // videogeheugen gebruikt, dan alsnog met alleen wat deze aanvraag nodig heeft.
            if (vast > context && (await LaadAsync(model, vast, cancellationToken)).Gelukt)
            {
                return (true, null);
            }

            var (gelukt, uitvoer) = await LaadAsync(model, context, cancellationToken);
            return gelukt ? (true, null) : (false, Laadfout(model, uitvoer));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not RequestGate.AlleenNodigException)
        {
            // lms ontbreekt, hangt of geeft een fout: dan doet LM Studio het zelf, zoals voor deze functie bestond.
            return (false, null);
        }
        finally
        {
            Slot.Release();
        }
    }

    /// <summary>
    /// Haalt alle modellen uit LM Studio - om de videokaart vrij te maken voor iets anders (tekenen via de
    /// beeldservice van ImageFunn, zie BeeldTools). Zonder `lms` gebeurt er niets.
    /// </summary>
    public static async Task OntlaadAllesAsync(CancellationToken cancellationToken)
    {
        if (Lms is null)
        {
            return;
        }

        await Slot.WaitAsync(cancellationToken);
        try
        {
            await VoerUitAsync("unload --all", cancellationToken);
        }
        finally
        {
            Slot.Release();
        }
    }

    /// <summary>
    /// Haalt alle grote modellen (chat, code, beeld) uit LM Studio's geheugen, embeddingmodellen niet - voordat Ollama
    /// een model laadt (zie OllamaContext). Zonder `lms` niets.
    /// </summary>
    public static async Task OntlaadGroteAsync(CancellationToken cancellationToken)
    {
        if (Lms is null)
        {
            return;
        }

        await Slot.WaitAsync(cancellationToken);
        try
        {
            foreach (var model in await AndereGroteModellenAsync(string.Empty, cancellationToken))
            {
                await VoerUitAsync($"unload \"{model}\"", cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // lms hangt of geeft een fout: dan ruimt LM Studio het na zijn ontlaadtijd zelf op.
        }
        finally
        {
            Slot.Release();
        }
    }

    /// <summary>
    /// Hoeveel vragen het geladen model tegelijk aankan: de "Max Concurrent" waarmee het in LM Studio geladen staat
    /// (`parallel` in `lms ps`). Null als dat niet te lezen is (geen lms, model niet geladen).
    /// </summary>
    public static async Task<int?> ParallelAsync(string model, CancellationToken cancellationToken)
    {
        if (Lms is null)
        {
            return null;
        }

        try
        {
            var (gelukt, uitvoer) = await LeesAsync("ps --json", cancellationToken);
            if (!gelukt || string.IsNullOrWhiteSpace(uitvoer))
            {
                return null;
            }

            using var document = JsonDocument.Parse(uitvoer);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var sleutel = item.TryGetProperty("modelKey", out var k) ? k.GetString() : null;
                var identifier = item.TryGetProperty("identifier", out var i) ? i.GetString() : null;

                if (string.Equals(sleutel, model, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(identifier, model, StringComparison.OrdinalIgnoreCase))
                {
                    return item.TryGetProperty("parallel", out var p) && p.TryGetInt32(out var waarde) && waarde > 0 ? waarde : null;
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Met hoeveel context dit model NU in LM Studio geladen staat (`lms ps`), of 0 als het niet geladen is of dat
    /// niet te lezen is. Voor de Goose-kaart: zo zie je of de context al meegegroeid is.
    /// </summary>
    public static async Task<int> GeladenContextAsync(string model, CancellationToken cancellationToken)
    {
        if (Lms is null || string.IsNullOrWhiteSpace(model))
        {
            return 0;
        }

        try
        {
            return (await ZoekGeladenAsync(model, cancellationToken))?.Context ?? 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Is het geladen model goed genoeg? Te klein: nooit. Te groot: alleen een model dat wij (of LM Studio zelf)
    /// geladen hebben wordt kleiner herladen; een handmatig geladen model laten we staan. Tot de vaste context van
    /// het model (<paramref name="vast"/>) is niets te groot.
    /// </summary>
    private static bool Past(Geladen geladen, int nodig, int vast)
    {
        if (geladen.Context < nodig)
        {
            return false;
        }

        return geladen.Handmatig || geladen.Context <= Math.Max(Math.Max(nodig * 2, 4096), vast);
    }

    private static Task<(bool Gelukt, string Uitvoer)> LaadAsync(string model, int context, CancellationToken cancellationToken) =>
        LeesAsync($"load \"{model}\" -c {context} --ttl {OntlaadNaSeconden} -y", cancellationToken, metFouten: true);

    private static async Task<Geladen?> ZoekGeladenAsync(string model, CancellationToken cancellationToken)
    {
        var (gelukt, uitvoer) = await LeesAsync("ps --json", cancellationToken);
        if (!gelukt || string.IsNullOrWhiteSpace(uitvoer))
        {
            return null;
        }

        using var document = JsonDocument.Parse(uitvoer);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var sleutel = item.TryGetProperty("modelKey", out var k) ? k.GetString() : null;
            var identifier = item.TryGetProperty("identifier", out var i) ? i.GetString() : null;

            if (!string.Equals(sleutel, model, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(identifier, model, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var context = item.TryGetProperty("contextLength", out var c) && c.TryGetInt32(out var waarde) ? waarde : 0;
            var heeftTtl = item.TryGetProperty("ttlMs", out var t) && t.ValueKind == JsonValueKind.Number;
            return new Geladen(identifier ?? sleutel ?? model, context, Handmatig: !heeftTtl);
        }

        return null;
    }

    /// <summary>
    /// De grote modellen (chat, code, beeld) die nu geladen staan, behalve <paramref name="model"/> zelf - ook die
    /// zonder ontlaadtijd (handmatig of buiten de broker om geladen). Embeddingmodellen tellen niet mee.
    /// </summary>
    private static async Task<List<string>> AndereGroteModellenAsync(string model, CancellationToken cancellationToken)
    {
        var (gelukt, uitvoer) = await LeesAsync("ps --json", cancellationToken);
        if (!gelukt || string.IsNullOrWhiteSpace(uitvoer))
        {
            return [];
        }

        var anderen = new List<string>();
        using var document = JsonDocument.Parse(uitvoer);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var soort = item.TryGetProperty("type", out var s) ? s.GetString() : null;
            var sleutel = item.TryGetProperty("modelKey", out var k) ? k.GetString() : null;
            var identifier = item.TryGetProperty("identifier", out var i) ? i.GetString() : null;

            if (!string.Equals(soort, "llm", StringComparison.OrdinalIgnoreCase) || identifier is null ||
                string.Equals(sleutel, model, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identifier, model, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            anderen.Add(identifier);
        }

        return anderen;
    }

    /// <summary>Een melding die zegt wat er aan de hand is. Bijna altijd is het videogeheugen vol.</summary>
    private static string Laadfout(string model, string uitvoer)
    {
        var geheugen = uitvoer.Contains("memory", StringComparison.OrdinalIgnoreCase)
            || uitvoer.Contains("allocate", StringComparison.OrdinalIgnoreCase)
            || uitvoer.Contains("kv cache", StringComparison.OrdinalIgnoreCase);

        return geheugen
            ? $"{model} kon niet geladen worden in LM Studio: te weinig videogeheugen. Een ander programma gebruikt de videokaart (bijvoorbeeld de beeldservice van ImageFunn tijdens een beeld- of video-opdracht). Probeer het opnieuw als dat klaar is."
            : $"{model} kon niet geladen worden in LM Studio. Kijk in LM Studio bij Developer > Logs wat er misging.";
    }

    private static async Task<bool> VoerUitAsync(string argumenten, CancellationToken cancellationToken)
    {
        var (gelukt, _) = await LeesAsync(argumenten, cancellationToken);
        return gelukt;
    }

    /// <summary>
    /// Voert `lms` uit en geeft wat het op de standaarduitvoer zei. De voortgangsbalk van `load` negeren we.
    /// Met <paramref name="metFouten"/> komt de foutuitvoer erachter - om een mislukt laden te kunnen uitleggen.
    /// </summary>
    private static async Task<(bool Gelukt, string Uitvoer)> LeesAsync(string argumenten, CancellationToken cancellationToken, bool metFouten = false)
    {
        using var proces = Process.Start(new ProcessStartInfo
        {
            FileName = Lms!,
            Arguments = argumenten,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });

        if (proces is null)
        {
            return (false, string.Empty);
        }

        using var limiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limiet.CancelAfter(LmsTijdlimiet);

        var uitvoer = proces.StandardOutput.ReadToEndAsync(limiet.Token);
        var fouten = proces.StandardError.ReadToEndAsync(limiet.Token);

        try
        {
            await proces.WaitForExitAsync(limiet.Token);
            return (proces.ExitCode == 0, metFouten ? await uitvoer + "\n" + await fouten : await uitvoer);
        }
        catch (OperationCanceledException)
        {
            try
            {
                proces.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // Al klaar.
            }

            throw;
        }
    }

    private static string? ZoekLms()
    {
        var pad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "bin", "lms.exe");
        return File.Exists(pad) ? pad : null;
    }
}
