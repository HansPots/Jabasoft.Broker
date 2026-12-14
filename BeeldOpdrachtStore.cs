using System.Text.Json;
using Jabasoft.Base.AiBroker;
using Jabasoft.Base.Logging;
using Microsoft.Data.SqlClient;

namespace Jabasoft.Broker;

/// <summary>Wat een opdracht naast de gewone velden nodig heeft. Bij een beeld uit de reeks niet gebruikt.</summary>
internal sealed record BeeldDetails(
    // video (bij "tekst" is Bron het beeld dat gelezen wordt)
    string? Bron = null,
    int Seconden = 3,
    string Kwaliteit = "snel",
    int Tussenbeelden = 2,
    string Werkstroom = "wan22_a14b_i2v",
    // taalmodel: de vraag zoals de aanvrager hem samenstelde; het model kiest de broker als hij aan de beurt is
    string Taak = "vertaalModel",
    string? TaalModel = null,
    double Temperatuur = 0.4,
    int MaxMinuten = 5,
    IReadOnlyList<ChatMessage>? Berichten = null,
    // voor Nu bezig en het tokenverbruik
    string? Onderdeel = null,
    // alleen voor het scherm van de Brug
    string? Doel = null,
    string? Wens = null,
    string? Schrijfsoort = null,
    string? Beeldmodel = null,
    // "film" en "service": de opdracht voor de beeldservice als JSON; "comfy": de invoer van de werkstroom als JSON
    string? Opdracht = null,
    // een knop in de Brug waar iemand op wacht: gaat vóór de reeks, ook als die stilstaat
    bool Direct = false,
    int Scenes = 0);

/// <summary>Eén opdracht in de beeldwachtrij van de broker.</summary>
internal sealed class BeeldOpdrachtRegel
{
    public const string Wachtend = "wachtend";
    public const string Bezig = "bezig";
    public const string Klaar = "klaar";
    public const string Mislukt = "mislukt";
    public const string Gestopt = "gestopt";

    public const string Beeld = "beeld";
    public const string Video = "video";
    /// <summary>Een omschrijving door het taalmodel tot prompt laten maken.</summary>
    public const string Schrijven = "prompt";
    /// <summary>Een beeld laten lezen (Beeld naar tekst).</summary>
    public const string Tekst = "tekst";
    /// <summary>Een hele film uit de reeks: de ontbrekende cast-beelden en dan de film.</summary>
    public const string Film = "film";
    /// <summary>Eén opdracht voor de beeldservice, zoals een scherm van de Brug hem samenstelde.</summary>
    public const string Service = "service";
    /// <summary>Eén ComfyUI-werkstroom voor een scherm van de Brug.</summary>
    public const string Comfy = "comfy";

    public string Soort { get; set; } = Beeld;

    /// <summary>Het job-id van de lopende opdracht bij de beeldservice; niet bewaard.</summary>
    public string? JobId { get; set; }
    public BeeldDetails Details { get; set; } = new();

    /// <summary>De tekst van het model bij een prompt of beschrijving; bij een film of "service" de laatste stand van de
    /// beeldservice (JSON) en bij "comfy" de gemaakte bestanden (JSON).</summary>
    public string? Resultaat { get; set; }

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public double Volgorde { get; set; }
    public string Status { get; set; } = Wachtend;

    /// <summary>Wie het beeld vroeg: "Brug" (een reeks), of het programma dat op het resultaat wacht.</summary>
    public string Applicatie { get; set; } = "Brug";

    public string Prompt { get; set; } = string.Empty;
    public string Negatief { get; set; } = string.Empty;
    public int Breedte { get; set; } = 1024;
    public int Hoogte { get; set; } = 1024;
    public int? Seed { get; set; }

    /// <summary>Het beeldmodel (leeg = de standaard van de service), het videomodel of het taalmodel.</summary>
    public string Model { get; set; } = string.Empty;

    public string? Melding { get; set; }
    public string? Bestand { get; set; }
    public double Voortgang { get; set; }
    public DateTimeOffset GemaaktOp { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? GestartOp { get; set; }
    public DateTimeOffset? KlaarOp { get; set; }

    // Alleen in de stand (niet bewaard): de hoeveelste hij naar verwachting is, in welke groep, en "Neem nu".
    public int? Beurt { get; set; }
    public int Laag { get; set; }
    public bool NeemNu { get; set; }
}

/// <summary>
/// De beeldwachtrij in JabasoftBroker.dbo.BeeldOpdrachten, zodat een reeks een herstart van de broker overleeft. Wat
/// alleen bij een video, prompt of beschrijving hoort staat ernaast in dbo.BeeldOpdrachtDetails. De wachtrij zelf werkt
/// uit het geheugen; lukt de database niet, dan gaat hij gewoon door zonder te bewaren.
/// </summary>
internal sealed class BeeldOpdrachtStore(IConfiguration configuration, ActivityLog log)
{
    private bool _gemeld;

    public List<BeeldOpdrachtRegel> Laad()
    {
        var lijst = new List<BeeldOpdrachtRegel>();
        Doe(verbinding =>
        {
            using var maak = new SqlCommand("""
                IF OBJECT_ID('dbo.BeeldOpdrachten') IS NULL
                CREATE TABLE dbo.BeeldOpdrachten (
                    Id           NVARCHAR(32)   NOT NULL CONSTRAINT PK_BeeldOpdrachten PRIMARY KEY,
                    Volgorde     FLOAT          NOT NULL,
                    Status       NVARCHAR(20)   NOT NULL,
                    Applicatie   NVARCHAR(100)  NOT NULL,
                    Prompt       NVARCHAR(MAX)  NOT NULL,
                    Negatief     NVARCHAR(MAX)  NOT NULL,
                    Breedte      INT            NOT NULL,
                    Hoogte       INT            NOT NULL,
                    Seed         INT            NULL,
                    Model        NVARCHAR(100)  NOT NULL,
                    Melding      NVARCHAR(MAX)  NULL,
                    Bestand      NVARCHAR(500)  NULL,
                    GemaaktOp    DATETIMEOFFSET NOT NULL,
                    GestartOp    DATETIMEOFFSET NULL,
                    KlaarOp      DATETIMEOFFSET NULL,
                    CreatedAtUtc DATETIME2      NOT NULL CONSTRAINT DF_BeeldOpdrachten_Created DEFAULT SYSUTCDATETIME(),
                    UpdatedAtUtc DATETIME2      NOT NULL CONSTRAINT DF_BeeldOpdrachten_Updated DEFAULT SYSUTCDATETIME())
                IF OBJECT_ID('dbo.BeeldOpdrachtDetails') IS NULL
                CREATE TABLE dbo.BeeldOpdrachtDetails (
                    Id           NVARCHAR(32)   NOT NULL CONSTRAINT PK_BeeldOpdrachtDetails PRIMARY KEY,
                    Soort        NVARCHAR(20)   NOT NULL,
                    Details      NVARCHAR(MAX)  NOT NULL,
                    Resultaat    NVARCHAR(MAX)  NULL,
                    CreatedAtUtc DATETIME2      NOT NULL CONSTRAINT DF_BeeldOpdrachtDetails_Created DEFAULT SYSUTCDATETIME(),
                    UpdatedAtUtc DATETIME2      NOT NULL CONSTRAINT DF_BeeldOpdrachtDetails_Updated DEFAULT SYSUTCDATETIME())
                """, verbinding);
            maak.ExecuteNonQuery();

            using var lees = new SqlCommand("""
                SELECT o.Id, o.Volgorde, o.Status, o.Applicatie, o.Prompt, o.Negatief, o.Breedte, o.Hoogte, o.Seed, o.Model,
                       o.Melding, o.Bestand, o.GemaaktOp, o.GestartOp, o.KlaarOp, d.Soort, d.Details, d.Resultaat
                FROM dbo.BeeldOpdrachten o LEFT JOIN dbo.BeeldOpdrachtDetails d ON d.Id = o.Id
                ORDER BY o.Volgorde
                """, verbinding);
            using var rij = lees.ExecuteReader();
            while (rij.Read())
            {
                lijst.Add(new BeeldOpdrachtRegel
                {
                    Id = rij.GetString(0),
                    Volgorde = rij.GetDouble(1),
                    Status = rij.GetString(2),
                    Applicatie = rij.GetString(3),
                    Prompt = rij.GetString(4),
                    Negatief = rij.GetString(5),
                    Breedte = rij.GetInt32(6),
                    Hoogte = rij.GetInt32(7),
                    Seed = rij.IsDBNull(8) ? null : rij.GetInt32(8),
                    Model = rij.GetString(9),
                    Melding = rij.IsDBNull(10) ? null : rij.GetString(10),
                    Bestand = rij.IsDBNull(11) ? null : rij.GetString(11),
                    GemaaktOp = rij.GetDateTimeOffset(12),
                    GestartOp = rij.IsDBNull(13) ? null : rij.GetDateTimeOffset(13),
                    KlaarOp = rij.IsDBNull(14) ? null : rij.GetDateTimeOffset(14),
                    Soort = rij.IsDBNull(15) ? BeeldOpdrachtRegel.Beeld : rij.GetString(15),
                    Details = rij.IsDBNull(16) ? new() : JsonSerializer.Deserialize<BeeldDetails>(rij.GetString(16)) ?? new(),
                    Resultaat = rij.IsDBNull(17) ? null : rij.GetString(17),
                });
            }
        });
        return lijst;
    }

    public void Bewaar(BeeldOpdrachtRegel o) => Doe(verbinding =>
    {
        using var opdracht = new SqlCommand("""
            UPDATE dbo.BeeldOpdrachten SET
                Volgorde = @volgorde, Status = @status, Applicatie = @applicatie, Prompt = @prompt, Negatief = @negatief,
                Breedte = @breedte, Hoogte = @hoogte, Seed = @seed, Model = @model, Melding = @melding, Bestand = @bestand,
                GemaaktOp = @gemaakt, GestartOp = @gestart, KlaarOp = @klaar, UpdatedAtUtc = SYSUTCDATETIME()
            WHERE Id = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.BeeldOpdrachten (Id, Volgorde, Status, Applicatie, Prompt, Negatief, Breedte, Hoogte, Seed,
                    Model, Melding, Bestand, GemaaktOp, GestartOp, KlaarOp)
                VALUES (@id, @volgorde, @status, @applicatie, @prompt, @negatief, @breedte, @hoogte, @seed,
                    @model, @melding, @bestand, @gemaakt, @gestart, @klaar);
            """, verbinding);
        opdracht.Parameters.AddWithValue("@id", o.Id);
        opdracht.Parameters.AddWithValue("@volgorde", o.Volgorde);
        opdracht.Parameters.AddWithValue("@status", o.Status);
        opdracht.Parameters.AddWithValue("@applicatie", o.Applicatie);
        opdracht.Parameters.AddWithValue("@prompt", o.Prompt);
        opdracht.Parameters.AddWithValue("@negatief", o.Negatief);
        opdracht.Parameters.AddWithValue("@breedte", o.Breedte);
        opdracht.Parameters.AddWithValue("@hoogte", o.Hoogte);
        opdracht.Parameters.AddWithValue("@seed", (object?)o.Seed ?? DBNull.Value);
        opdracht.Parameters.AddWithValue("@model", o.Model);
        opdracht.Parameters.AddWithValue("@melding", (object?)o.Melding ?? DBNull.Value);
        opdracht.Parameters.AddWithValue("@bestand", (object?)o.Bestand ?? DBNull.Value);
        opdracht.Parameters.AddWithValue("@gemaakt", o.GemaaktOp);
        opdracht.Parameters.AddWithValue("@gestart", (object?)o.GestartOp ?? DBNull.Value);
        opdracht.Parameters.AddWithValue("@klaar", (object?)o.KlaarOp ?? DBNull.Value);
        opdracht.ExecuteNonQuery();

        if (o.Soort == BeeldOpdrachtRegel.Beeld)
        {
            return;
        }

        using var details = new SqlCommand("""
            UPDATE dbo.BeeldOpdrachtDetails SET
                Soort = @soort, Details = @details, Resultaat = @resultaat, UpdatedAtUtc = SYSUTCDATETIME()
            WHERE Id = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.BeeldOpdrachtDetails (Id, Soort, Details, Resultaat) VALUES (@id, @soort, @details, @resultaat);
            """, verbinding);
        details.Parameters.AddWithValue("@id", o.Id);
        details.Parameters.AddWithValue("@soort", o.Soort);
        details.Parameters.AddWithValue("@details", JsonSerializer.Serialize(o.Details));
        details.Parameters.AddWithValue("@resultaat", (object?)o.Resultaat ?? DBNull.Value);
        details.ExecuteNonQuery();
    });

    /// <summary>Haalt een regel uit de wachtrij; het beeld zelf blijft staan.</summary>
    public void Verwijder(string id) => Doe(verbinding =>
    {
        using var opdracht = new SqlCommand("DELETE FROM dbo.BeeldOpdrachten WHERE Id = @id; DELETE FROM dbo.BeeldOpdrachtDetails WHERE Id = @id", verbinding);
        opdracht.Parameters.AddWithValue("@id", id);
        opdracht.ExecuteNonQuery();
    });

    private void Doe(Action<SqlConnection> werk)
    {
        try
        {
            using var verbinding = new SqlConnection(BrokerDatabase.Verbinding(configuration));
            verbinding.Open();
            werk(verbinding);
        }
        catch (SqlException fout)
        {
            if (!_gemeld)
            {
                _gemeld = true;
                log.Add("broker", $"Beeldwachtrij wordt niet bewaard: {fout.Message}");
            }
        }
    }
}
