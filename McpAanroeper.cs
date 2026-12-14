namespace Jabasoft.Broker;

/// <summary>Welk programma een MCP-tool aanroept, voor de wachtrij en de voorrang (zie <see cref="Voorrang"/>).</summary>
internal static class McpAanroeper
{
    /// <summary>
    /// Eerst de eigen kopregel X-Jabasoft-App (Hermes krijgt hem mee via zijn instellingen, zie HermesConfigStore),
    /// dan de User-Agent; wie zich niet bekendmaakt is "MCP".
    /// </summary>
    public static string Naam(HttpContext? context)
    {
        var opgegeven = context?.Request.Headers["X-Jabasoft-App"].ToString().Trim();
        if (!string.IsNullOrEmpty(opgegeven))
        {
            return opgegeven.Length > 40 ? opgegeven[..40] : opgegeven;
        }

        var agent = context?.Request.Headers.UserAgent.ToString() ?? string.Empty;
        return agent.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "Claude"
            : agent.Contains("hermes", StringComparison.OrdinalIgnoreCase) ? "Hermes"
            : "MCP";
    }
}
