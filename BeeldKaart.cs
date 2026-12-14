using System.Net;
using Jabasoft.Base.Logging;

namespace Jabasoft.Broker;

/// <summary>
/// Wat de broker over de beeldservice van ImageFunn bijhoudt, los van wie hem gebruikt:
/// <list type="bullet">
/// <item><see cref="Service"/>: de service doet één opdracht tegelijk. Wie er een opdracht in zet (<see cref="BeeldWachtrij"/>,
/// <see cref="BeeldTools"/>) houdt dit slot vast tot die opdracht af is. <see cref="RequestGate"/> neemt het samen
/// met de beurt op de videokaart: anders kan een opdracht de een vasthouden terwijl hij op de ander wacht (een film
/// die zelf op de videokaart wacht voor ComfyUI, of de applicatie met voorrang die op de service wacht).</item>
/// <item>Of de service nog een beeldmodel geladen kan hebben. Dat blijft staan voor het volgende beeld, en gaat er pas
/// uit als iets anders de kaart nodig heeft (<see cref="MaakVrijAsync"/>, vlak voor een vraag aan een taalmodel).</item>
/// </list>
/// </summary>
internal sealed class BeeldKaart(IHttpClientFactory httpClients, ActivityLog log)
{
    // Niet "localhost": uvicorn luistert alleen op 127.0.0.1 en dan kost ::1 eerst 2 seconden.
    public const string ServiceUrl = "http://127.0.0.1:5330";

    private readonly SemaphoreSlim _vrijmaken = new(1, 1);

    // Begint op "misschien": na een herstart van de broker kan de service nog een model vasthouden.
    private volatile bool _geladen = true;

    public SemaphoreSlim Service { get; } = new(1, 1);

    /// <summary>Er liep een beeldopdracht: de service kan zijn model nog in het videogeheugen hebben.</summary>
    public void KanGeladenZijn() => _geladen = true;

    /// <summary>Laat de beeldservice zijn model loslaten (hij stopt dan zelf), als hij er een kan hebben.</summary>
    public async Task MaakVrijAsync(CancellationToken ct)
    {
        await _vrijmaken.WaitAsync(ct);
        try
        {
            if (!_geladen)
            {
                return;
            }

            using var antwoord = await httpClients.CreateClient("beeld").PostAsync(ServiceUrl + "/ontladen", null, ct);
            if (antwoord.StatusCode == HttpStatusCode.Conflict)
            {
                return; // er loopt een opdracht: de volgende keer opnieuw
            }

            _geladen = false;
            if ((await antwoord.Content.ReadAsStringAsync(ct)).Contains("true", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct); // het proces even de tijd geven om te stoppen
                log.Add("broker", "Beeldservice ontladen: de videokaart is vrij voor het taalmodel");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            _geladen = false; // draait niet: dan houdt hij de kaart ook niet vast
        }
        finally
        {
            _vrijmaken.Release();
        }
    }
}
