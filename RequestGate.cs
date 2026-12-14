using System.Collections.Concurrent;
using Jabasoft.Base.AiBroker;

namespace Jabasoft.Broker;

/// <summary>
/// The "wachtrij" (queue) and the "check bereikbaarheid eenmalig" (check
/// reachability once) parts of the broker.
///
/// Concurrency, per (provider, serverUrl):
/// - Staat er niets te lopen, dan mag een vraag altijd door. Die eerste vraag
///   mag het model laden, herladen of andere modellen uit het geheugen halen.
/// - Loopt er al iets met HETZELFDE model, dan mag een volgende vraag meteen
///   mee, zolang het model dat aankan: bij LM Studio het aantal gelijktijdige
///   voorspellingen van het geladen model ("Max Concurrent", `parallel` in
///   `lms ps`), anders Broker:MaxConcurrentPerServer (1).
/// - Een vraag voor een ANDER model, of een die alles voor zich alleen nodig
///   heeft (tekenen: alle modellen eruit), wacht tot er niets meer loopt. Zolang
///   zo'n vraag wacht, schuiven er geen nieuwe meelopers aan, anders komt hij
///   nooit aan de beurt.
/// - Een model herladen mag alleen wie er alleen op zit (zie
///   <see cref="ProbeerHerlaadrecht"/>); zo haalt LmStudioContext nooit een model
///   weg onder een vraag die nog loopt. Heeft een meeloper meer context nodig
///   dan er geladen staat, dan gaat hij terug in de rij en wacht hij tot hij
///   alleen is (<see cref="AlleenNodigException"/>).
/// - Eén applicatie kan voorrang hebben (zie <see cref="Voorrang"/>): wacht zij,
///   dan begint er niets anders, en kort na haar laatste vraag begint er niets
///   dat haar model uit het geheugen zou halen.
///   Zij wacht wel tot klaar is wat voor het geladen model al eerder wachtte, zodat er niet onnodig van model
///   gewisseld wordt (films hoeven niet eerst af).
/// - "Neem nu" (<see cref="NeemNu"/>) gaat als eerste na wat er loopt, met of zonder modelwissel.
/// - Heeft een vraag ook de beeldservice nodig (<see cref="Aanvrager.Middel"/>),
///   dan komt hij pas binnen als die vrij is en neemt de poort hem mee. Zo houdt
///   een wachtende vraag de service nooit bezet.
///
/// Reachability/model list: cached per (provider, serverUrl) for a short
/// TTL (Broker:ReachabilityCacheSeconds) - the model-list call doubles as
/// the reachability probe, so multiple apps asking around the same time
/// share one cached result instead of each hitting the LLM server.
/// </summary>
internal sealed class RequestGate(ProviderClient providerClient, IConfiguration configuration, BeeldKaart beeldKaart, Voorrang voorrang)
{
    /// <summary>Zo vaak kijkt een wachtende vraag zelf opnieuw: het wachten op de applicatie met voorrang loopt af zonder seintje.</summary>
    private static readonly TimeSpan Peilen = TimeSpan.FromSeconds(1);
    /// <summary>Statisch: LmStudioContext (ook statisch) moet kunnen vragen wie er op een model zit.</summary>
    private static readonly ConcurrentDictionary<string, Server> Servers = new();

    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, ModelListResult Result)> _modelCache = new();

    private int MaxConcurrentPerServer => configuration.GetValue("Broker:MaxConcurrentPerServer", 1);

    /// <summary>De nummers van wachtende vragen waarvoor "Neem nu" gekozen is.</summary>
    private readonly ConcurrentDictionary<long, bool> _neemNu = new();

    /// <summary>Het taalmodel dat het laatst aan de beurt was; null = daarna (of nog alleen) beeld of video.</summary>
    private volatile string? _laatsteTaalmodel;

    /// <summary>Er staat in de beeldrij een "Neem nu" klaar die nog niet bij de poort is. Mag het slot van de rij niet nemen.</summary>
    public Func<bool>? BeeldNeemNu { get; set; }

    /// <summary>De beeldrij heeft voor het geladen beeldmodel nog werk van vóór dit moment. Mag het slot van de rij niet nemen.</summary>
    public Func<DateTimeOffset, bool>? BeeldAfTeMaken { get; set; }

    /// <summary>Is het beeldmodel nog geladen, dus niet sindsdien voor een taalmodel weggehaald?</summary>
    public bool BeeldGeladen => _laatsteTaalmodel is null;

    /// <summary>"Neem nu" voor een wachtende vraag. Onwaar als er geen vraag met dit nummer wacht.</summary>
    public bool NeemNu(long vraagId)
    {
        foreach (var server in Servers.Values)
        {
            lock (server.Slot)
            {
                if (vraagId != 0 && server.Wachtenden.Any(w => w.Wie.Id == vraagId))
                {
                    _neemNu.Clear();
                    _neemNu[vraagId] = true;
                    server.Meld();
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Wacht er een taalvraag van de applicatie met voorrang? Dan maakt de beeldrij eerst het geladen model af.</summary>
    public bool VoorrangWacht()
    {
        foreach (var server in Servers.Values)
        {
            lock (server.Slot)
            {
                if (server.Wachtenden.Any(w => w.Model is not null && HeeftVoorrang(w)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>De toestand van één server: wat er loopt en met welk model.</summary>
    private sealed class Server
    {
        public readonly Lock Slot = new();

        /// <summary>Het model van de lopende vragen; null als er niets loopt of als de lopende vraag alles nodig heeft.</summary>
        public string? Model;

        public int Lopend;

        /// <summary>De lopende vraag heeft de server voor zich alleen (tekenen, of een meeloper die moest herladen).</summary>
        public bool Alleen;

        /// <summary>Er wordt nu een model geladen of herladen: dan schuift er niemand aan.</summary>
        public bool Herladen;

        /// <summary>Wie er op een beurt wacht.</summary>
        public readonly List<Wachter> Wachtenden = [];

        public TaskCompletionSource Veranderd = NieuwSignaal();

        public void Meld()
        {
            Veranderd.TrySetResult();
            Veranderd = NieuwSignaal();
        }

        private static TaskCompletionSource NieuwSignaal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Wachter(Aanvrager Wie, string? Model, bool MoetLeeg)
    {
        public DateTimeOffset Sinds { get; } = Wie.Sinds ?? DateTimeOffset.Now;

        /// <summary>Kan deze wachter pas binnen als er niets meer loopt? Zo ja, dan geen nieuwe meelopers voor hem uit.</summary>
        public bool WiltLeeg(Server server) => MoetLeeg || !string.Equals(server.Model, Model, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MiddelBezet(Wachter wachter) => wachter.Wie.Middel is { CurrentCount: 0 };

    private bool HeeftVoorrang(Wachter wachter) => voorrang.Heeft(wachter.Wie.Applicatie, wachter.Wie.Deel);

    private bool IsNeemNu(Wachter wachter) => wachter.Wie.NeemNu || wachter.Wie.Id != 0 && _neemNu.ContainsKey(wachter.Wie.Id);

    /// <summary>Zou deze vraag een ander model in het geheugen zetten?</summary>
    private bool Wisselt(Wachter wachter) => !string.Equals(wachter.Model, _laatsteTaalmodel, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gebruikt deze wachter het geladen model en stond hij al klaar vóór <paramref name="grens"/>?</summary>
    private bool Afmaakt(Wachter wachter, DateTimeOffset grens) =>
        wachter.Sinds < grens &&
        (wachter.Model is null
            ? wachter.Wie.Afmaken && BeeldGeladen
            : string.Equals(wachter.Model, _laatsteTaalmodel, StringComparison.OrdinalIgnoreCase));

    /// <summary>Moet deze wachter een ander voor laten gaan ("Neem nu" of voorrang)? Aanroepen onder server.Slot.</summary>
    private bool DoorVoorrang(Server server, Wachter wachter)
    {
        if (wachter.Wie.NietUitstellen || IsNeemNu(wachter))
        {
            return false;
        }

        if (!wachter.Wie.Klein &&
            (BeeldNeemNu?.Invoke() == true || server.Wachtenden.Any(w => IsNeemNu(w) && !MiddelBezet(w))))
        {
            return true;
        }

        if (voorrang.Instelling.Applicatie is null)
        {
            return false;
        }

        if (HeeftVoorrang(wachter))
        {
            // Wisselt zij van model, dan eerst wat voor het geladen model al klaarstond.
            return !wachter.Wie.Klein && Wisselt(wachter) &&
                   (server.Wachtenden.Any(w => !HeeftVoorrang(w) && !MiddelBezet(w) && Afmaakt(w, wachter.Sinds)) ||
                    wachter.Model is not null && BeeldGeladen && BeeldAfTeMaken?.Invoke(wachter.Sinds) == true);
        }

        var voor = server.Wachtenden.Where(HeeftVoorrang).ToList();
        if (voor.Count > 0)
        {
            if (voor.All(v => Wisselt(v) && Afmaakt(wachter, v.Sinds)))
            {
                return false;
            }

            // Wacht zij alleen op iets dat een ander vasthoudt (een film op de beeldservice), dan moet die ander juist door.
            return voor.Any(w => !MiddelBezet(w));
        }

        return voorrang.Uitstellen(wachter.Model, wachter.Wie.Klein);
    }

    private bool Geblokkeerd(Server server, Wachter wachter) => MiddelBezet(wachter) || DoorVoorrang(server, wachter);

    /// <summary>De nummers (uit <see cref="AiWachtrij"/>) van de vragen die nu wachten vanwege de voorrang.</summary>
    public IReadOnlyList<long> WachtOpVoorrang()
    {
        var nummers = new List<long>();
        foreach (var server in Servers.Values)
        {
            lock (server.Slot)
            {
                nummers.AddRange(server.Wachtenden.Where(w => w.Wie.Id != 0 && !HeeftVoorrang(w) && DoorVoorrang(server, w)).Select(w => w.Wie.Id));
            }
        }

        return nummers;
    }
    /// <summary>Een meeloper had meer context nodig dan er geladen staat; hij moet het opnieuw proberen als hij alleen is.</summary>
    internal sealed class AlleenNodigException() : Exception("Deze vraag moet wachten tot het model vrij is om te herladen.");

    /// <summary>
    /// Mag de aanroeper <paramref name="model"/> nu laden of herladen? Ja als er niemand anders op dat model zit
    /// (of als het buiten de wachtrij om gevraagd wordt). Het resultaat moet na het laden worden losgelaten (Dispose):
    /// zolang het vastgehouden wordt, schuift er niemand aan. Null = nee, er lopen nog andere vragen op dit model.
    /// </summary>
    public static IDisposable? ProbeerHerlaadrecht(string model)
    {
        foreach (var server in Servers.Values)
        {
            lock (server.Slot)
            {
                if (server.Lopend == 0 || !string.Equals(server.Model, model, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (server.Lopend > 1)
                {
                    return null;
                }

                server.Herladen = true;
                return new Herlaadrecht(server);
            }
        }

        return new Herlaadrecht(null);
    }

    private sealed class Herlaadrecht(Server? server) : IDisposable
    {
        private Server? _server = server;

        public void Dispose()
        {
            var server = Interlocked.Exchange(ref _server, null);
            if (server is null)
            {
                return;
            }

            lock (server.Slot)
            {
                server.Herladen = false;
                server.Meld();
            }
        }
    }

    /// <summary>
    /// Wacht tot deze vraag aan de beurt is. <paramref name="model"/> null of <paramref name="alleen"/>: wachten
    /// tot er niets meer loopt. Geeft terug of de vraag als meeloper binnenkwam.
    /// </summary>
    private async Task<bool> BinnenAsync(AiProvider provider, string serverUrl, string? model, bool alleen, Aanvrager wie, CancellationToken cancellationToken)
    {
        var server = Servers.GetOrAdd(Key(provider, serverUrl), _ => new Server());
        var moetLeeg = alleen || model is null;
        var wachter = new Wachter(wie, model, moetLeeg);

        lock (server.Slot)
        {
            server.Wachtenden.Add(wachter);
        }

        try
        {
            while (true)
            {
                Task wacht;
                var probeerMee = false;

                lock (server.Slot)
                {
                    if (!Geblokkeerd(server, wachter))
                    {
                        // Het middel en de beurt in één keer: pas als allebei kan.
                        if (server.Lopend == 0 && (wie.Middel is null || wie.Middel.Wait(0)))
                        {
                            server.Lopend = 1;
                            server.Model = model;
                            server.Alleen = moetLeeg;
                            Begonnen(wie, model);
                            return false;
                        }

                        probeerMee = !moetLeeg && server.Lopend > 0 && KanMee(server, model!);
                    }

                    wacht = server.Veranderd.Task;
                }

                if (probeerMee)
                {
                    // Buiten het slot: `lms ps` duurt even.
                    var parallel = await ParallelAsync(provider, model!, cancellationToken);

                    lock (server.Slot)
                    {
                        if (server.Lopend == 0)
                        {
                            continue;
                        }

                        if (!Geblokkeerd(server, wachter) && KanMee(server, model!) && server.Lopend < parallel)
                        {
                            server.Lopend++;
                            Begonnen(wie, model);
                            return true;
                        }

                        wacht = server.Veranderd.Task;
                    }
                }

                await Task.WhenAny(wacht, Task.Delay(Peilen, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            lock (server.Slot)
            {
                server.Wachtenden.Remove(wachter);
                if (wie.Id != 0 && !cancellationToken.IsCancellationRequested)
                {
                    _neemNu.TryRemove(wie.Id, out _);
                }

                server.Meld();
            }
        }
    }

    private bool KanMee(Server server, string model) =>
        !server.Alleen && !server.Herladen &&
        string.Equals(server.Model, model, StringComparison.OrdinalIgnoreCase) &&
        !server.Wachtenden.Any(w => w.WiltLeeg(server) && !Geblokkeerd(server, w));

    // Een klein model (embedding) zegt niets over welk model de applicatie gebruikt: niet meetellen.
    private void Begonnen(Aanvrager wie, string? model)
    {
        if (!wie.Klein)
        {
            _laatsteTaalmodel = model;
            voorrang.Begonnen(wie.Applicatie, model, wie.Deel);
        }
    }

    private void Buiten(AiProvider provider, string serverUrl, Aanvrager wie)
    {
        if (!wie.Klein)
        {
            voorrang.Klaar(wie.Applicatie, wie.Deel);
        }

        var server = Servers.GetOrAdd(Key(provider, serverUrl), _ => new Server());
        lock (server.Slot)
        {
            server.Lopend--;
            if (server.Lopend <= 0)
            {
                server.Lopend = 0;
                server.Model = null;
                server.Alleen = false;
            }

            server.Meld();
        }
    }

    /// <summary>Hoeveel vragen het model tegelijk aankan. Alleen LM Studio vertelt dat; anders de instelling (1).</summary>
    private async Task<int> ParallelAsync(AiProvider provider, string model, CancellationToken cancellationToken)
    {
        if (provider == AiProvider.LmStudio && await LmStudioContext.ParallelAsync(model, cancellationToken) is { } parallel)
        {
            return parallel;
        }

        return MaxConcurrentPerServer;
    }

    private TimeSpan ReachabilityCacheTtl => TimeSpan.FromSeconds(configuration.GetValue("Broker:ReachabilityCacheSeconds", 15));

    public async Task<ModelListResult> GetModelsAsync(AiProvider provider, string serverUrl, CancellationToken cancellationToken)
    {
        var key = Key(provider, serverUrl);

        if (_modelCache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.FetchedAt < ReachabilityCacheTtl)
        {
            return cached.Result;
        }

        var result = await providerClient.ListModelsAsync(provider, serverUrl, cancellationToken);
        _modelCache[key] = (DateTimeOffset.UtcNow, result);
        return result;
    }

    /// <param name="model">Het model van deze vraag; null = de server voor zich alleen (tekenen).</param>
    /// <param name="wie">Wie het vraagt: voor de voorrang en wat er naast de beurt vrij moet zijn.</param>
    /// <param name="opBeurt">Gaat af op het moment dat deze aanroep aan de beurt is - voor de wachtrij (zie AiWachtrij).</param>
    public async Task<T> RunGatedAsync<T>(AiProvider provider, string serverUrl, string? model, Aanvrager wie, Func<Task<T>> action, CancellationToken cancellationToken, Action? opBeurt = null)
    {
        var alleen = false;

        while (true)
        {
            await BinnenAsync(provider, serverUrl, model, alleen, wie, cancellationToken);
            try
            {
                opBeurt?.Invoke();
                if (model is not null)
                {
                    await beeldKaart.MaakVrijAsync(cancellationToken); // een taalmodel: het beeldmodel eruit
                }

                return await action();
            }
            catch (AlleenNodigException) when (!alleen)
            {
                // Er is nog niets teruggegeven: opnieuw, zodra deze vraag alleen is en mag herladen.
                alleen = true;
            }
            finally
            {
                Buiten(provider, serverUrl, wie);
            }
        }
    }

    /// <summary>
    /// Hetzelfde wachten op je beurt, maar voor een antwoord dat stukje
    /// bij beetje binnenkomt: de beurt wordt vastgehouden zolang de
    /// stroom loopt en pas losgelaten als hij afgelopen is. Zou dat niet
    /// zo zijn, dan telde de broker een lopende vraag niet mee en kon hij
    /// een model herladen of verwisselen terwijl er nog een antwoord komt.
    /// </summary>
    public async IAsyncEnumerable<T> RunGatedStreamAsync<T>(
        AiProvider provider,
        string serverUrl,
        string? model,
        Aanvrager wie,
        Func<IAsyncEnumerable<T>> action,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Action? opBeurt = null)
    {
        ArgumentNullException.ThrowIfNull(action);

        var alleen = false;

        while (true)
        {
            await BinnenAsync(provider, serverUrl, model, alleen, wie, cancellationToken);
            var opnieuw = false;
            try
            {
                opBeurt?.Invoke();
                if (model is not null)
                {
                    await beeldKaart.MaakVrijAsync(cancellationToken);
                }

                var stroom = action().WithCancellation(cancellationToken).GetAsyncEnumerator();
                await using (stroom)
                {
                    var iets = false;
                    while (true)
                    {
                        // Een yield mag niet in een try met catch staan, dus eerst het volgende stukje ophalen.
                        bool heeft;
                        try
                        {
                            heeft = await stroom.MoveNextAsync();
                        }
                        catch (AlleenNodigException) when (!alleen && !iets)
                        {
                            // Nog niets teruggegeven: opnieuw, zodra deze vraag alleen is en mag herladen.
                            opnieuw = true;
                            break;
                        }

                        if (!heeft)
                        {
                            break;
                        }

                        iets = true;
                        yield return stroom.Current;
                    }
                }
            }
            finally
            {
                Buiten(provider, serverUrl, wie);
            }

            if (!opnieuw)
            {
                yield break;
            }

            alleen = true;
        }
    }

    private static string Key(AiProvider provider, string serverUrl) => $"{provider}:{serverUrl.TrimEnd('/')}";
}
