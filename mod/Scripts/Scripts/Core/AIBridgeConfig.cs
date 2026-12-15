using System.Collections.Generic;
using System.Globalization;
using System.IO;

public static class AIBridgeConfig
{
    public const int DefaultPort = 8331;

    public static bool TryParsePort(string text, out int port)
    {
        string value = text?.Trim().Trim('\uFEFF').Trim();
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port >= 1 && port <= 65535) return true;
        port = 0;
        return false;
    }

    public static bool TryReadPortFromConfigJson(string json, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var config = AISceneJson.Parse(json.TrimStart('\uFEFF')) as Dictionary<string, object>;
            return config != null && config.TryGetValue("port", out var value)
                && value is AISceneJson.JNum number && !number.Text.StartsWith("0")
                && TryParsePort(number.Text, out port);
        }
        catch { return false; }
    }

    public static int ResolvePort(string aiPlayersDir, string bridgeConfigPath, out string source)
    {
        try
        {
            string file = Path.Combine(aiPlayersDir, "bridge-port.txt");
            if (File.Exists(file) && TryParsePort(File.ReadAllText(file), out int port))
            {
                source = "bridge-port.txt";
                return port;
            }
        }
        catch { }
        try
        {
            if (File.Exists(bridgeConfigPath) && TryReadPortFromConfigJson(File.ReadAllText(bridgeConfigPath), out int port))
            {
                source = "config.json";
                return port;
            }
        }
        catch { }
        source = "default";
        return DefaultPort;
    }

    public static string UrlForPort(int port) => "http://127.0.0.1:" + port;
}
