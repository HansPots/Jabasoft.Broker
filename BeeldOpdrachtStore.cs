using Jabasoft.Base.Logging;
using Microsoft.Data.SqlClient;

namespace Jabasoft.Broker;

/// <summary>Eén beeld in de beeldwachtrij van de broker.</summary>
internal sealed class BeeldOpdrachtRegel
{
    public const string Wachtend = "wachtend";
    public const string Bezig = "bezig";
    public const string Klaar = "klaar";
    public const string Mislukt = "mislukt";
    public const string Gestopt = "gestopt";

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

    /// <summary>Het beeldmodel; leeg = de standaard van de service.</summary>
    public string Model { get; set; } = string.Empty;

    public string? Melding { get; set; }
    public string? Bestand { get; set; }
    public double Voortgang { get; set; }
    public DateTimeOffset GemaaktOp { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? GestartOp { get; set; }
    public DateTimeOffset? KlaarOp { get; set; }
}

/// <summary>
/// De beeldwachtrij in JabasoftBroker.dbo.BeeldOpdrachten, zodat een reeks een herstart van de broker overleeft. De
/// wachtrij zelf werkt uit het geheugen; lukt de database niet, dan gaat hij gewoon door zonder te bewaren.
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
                """, verbinding);
            maak.ExecuteNonQuery();

            using var lees = new SqlCommand("""
                SELECT Id, Volgorde, Status, Applicatie, Prompt, Negatief, Breedte, Hoogte, Seed, Model, Melding, Bestand,
                       GemaaktOp, GestartOp, KlaarOp
                FROM dbo.BeeldOpdrachten ORDER BY Volgorde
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
    });

    /// <summary>Haalt een regel uit de wachtrij; het beeld zelf blijft staan.</summary>
    public void Verwijder(string id) => Doe(verbinding =>
    {
        using var opdracht = new SqlCommand("DELETE FROM dbo.BeeldOpdrachten WHERE Id = @id", verbinding);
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
