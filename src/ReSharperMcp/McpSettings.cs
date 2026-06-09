using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp
{
    public class McpSettings
    {
        public const string DefaultHost = "127.0.0.1";
        public const int DefaultPort = 23741;

        [JsonProperty("host")]
        public string Host { get; set; } = DefaultHost;

        [JsonProperty("port")]
        public int Port { get; set; } = DefaultPort;

        [JsonProperty("serverEnabled")]
        public bool ServerEnabled { get; set; } = true;

        [JsonProperty("disabledTools")]
        public List<string> DisabledTools { get; set; } = new List<string>();

        public McpSettings Clone()
        {
            return new McpSettings
            {
                Host = Host,
                Port = Port,
                ServerEnabled = ServerEnabled,
                DisabledTools = new List<string>(DisabledTools ?? new List<string>())
            };
        }

        public HashSet<string> DisabledToolSet()
        {
            return new HashSet<string>(DisabledTools ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        }
    }

    public static class McpSettingsStore
    {
        public static string SettingsPath
        {
            get
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData))
                    appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(appData, "ReSharperMcp", "settings.json");
            }
        }

        public static McpSettings Load()
        {
            var path = SettingsPath;
            if (File.Exists(path))
            {
                try
                {
                    var settings = JsonConvert.DeserializeObject<McpSettings>(File.ReadAllText(path));
                    return Normalize(settings ?? new McpSettings(), useEnvironmentPort: false);
                }
                catch
                {
                    return Normalize(new McpSettings(), useEnvironmentPort: true);
                }
            }

            return Normalize(new McpSettings(), useEnvironmentPort: true);
        }

        public static void Save(McpSettings settings)
        {
            settings = Normalize(settings, useEnvironmentPort: false);
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonConvert.SerializeObject(settings, Formatting.Indented));
        }

        public static McpSettings FromJObject(JObject value, McpSettings fallback)
        {
            var settings = (fallback ?? new McpSettings()).Clone();

            if (value == null)
                return Normalize(settings, useEnvironmentPort: false);

            var host = value["host"]?.ToString();
            if (!string.IsNullOrWhiteSpace(host))
                settings.Host = host.Trim();

            var portToken = value["port"];
            if (portToken != null && int.TryParse(portToken.ToString(), out var port))
                settings.Port = port;

            var enabledToken = value["serverEnabled"];
            if (enabledToken != null && bool.TryParse(enabledToken.ToString(), out var enabled))
                settings.ServerEnabled = enabled;

            var disabledTools = value["disabledTools"] as JArray;
            if (disabledTools != null)
            {
                settings.DisabledTools = new List<string>();
                foreach (var item in disabledTools)
                {
                    var name = item?.ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                        settings.DisabledTools.Add(name.Trim());
                }
            }

            return Normalize(settings, useEnvironmentPort: false);
        }

        public static McpSettings Normalize(McpSettings settings, bool useEnvironmentPort)
        {
            settings = settings ?? new McpSettings();

            if (string.IsNullOrWhiteSpace(settings.Host))
                settings.Host = McpSettings.DefaultHost;
            settings.Host = settings.Host.Trim();

            if ((settings.Port <= 0 || settings.Port > 65535) && useEnvironmentPort)
            {
                var envPort = Environment.GetEnvironmentVariable("RESHARPER_MCP_PORT");
                if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out var port))
                    settings.Port = port;
            }

            if (settings.Port <= 0 || settings.Port > 65535)
                settings.Port = McpSettings.DefaultPort;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalizedTools = new List<string>();
            foreach (var tool in settings.DisabledTools ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(tool))
                    continue;
                var name = tool.Trim();
                if (seen.Add(name))
                    normalizedTools.Add(name);
            }
            normalizedTools.Sort(StringComparer.OrdinalIgnoreCase);
            settings.DisabledTools = normalizedTools;

            return settings;
        }
    }
}
