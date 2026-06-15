using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using JetBrains.Application;
using JetBrains.Application.Parts;
using JetBrains.Lifetimes;
using JetBrains.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ReSharperMcp.Protocol;

namespace ReSharperMcp
{
    [ShellComponent(Instantiation.ContainerAsyncAnyThreadSafe)]
    public class McpShellComponent : IDisposable
    {
        private const int MaxPortAttempts = 10;
        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private readonly McpRefreshCoordinator _refreshCoordinator = new McpRefreshCoordinator();
        private McpHttpServer _server;
        private McpSettings _settings;
        private int _primaryPort;
        private string _host;
        private bool _isPrimary;

        public int Port => _server?.Port ?? 0;
        internal McpRefreshCoordinator RefreshCoordinator => _refreshCoordinator;

        public McpShellComponent(Lifetime lifetime, ILogger logger)
        {
            _logger = logger;
            _settings = McpSettingsStore.Load();
            _host = _settings.Host;
            _primaryPort = _settings.Port;

            StartInitialServer();

            var watchdog = new Timer(_ => WatchdogPing(), null,
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30));
            lifetime.OnTermination(() => watchdog.Dispose());
            lifetime.OnTermination(this);
        }

        public void RegisterSolution(string solutionName, string solutionPath,
            List<ToolDefinition> tools, Dictionary<string, Func<JObject, object>> handlers)
        {
            McpHttpServer server;
            bool isPrimary;
            lock (_lock)
            {
                server = _server;
                isPrimary = _isPrimary;
            }

            if (server == null) return;

            server.RegisterSolution(solutionName, solutionPath, tools, handlers);
            _logger.Info($"Registered solution '{solutionName}' locally on {server.DisplayUrl}");

            if (!isPrimary)
                NotifyPrimary("internal/register", solutionName, solutionPath, tools);
        }

        public void UnregisterSolution(string solutionPath)
        {
            McpHttpServer server;
            bool isPrimary;
            lock (_lock)
            {
                server = _server;
                isPrimary = _isPrimary;
            }

            if (server == null) return;

            server.UnregisterSolution(solutionPath);

            if (!isPrimary)
                NotifyPrimaryDeregister(solutionPath);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _server?.Stop();
            }
            _logger.Info("ReSharper MCP server stopped");
        }

        private void StartInitialServer()
        {
            var basePort = _settings.Port;

            for (var attempt = 0; attempt < MaxPortAttempts; attempt++)
            {
                var tryPort = basePort + attempt;
                var tryServer = CreateServer(_settings.Host, tryPort, _settings);
                try
                {
                    tryServer.Start();
                    lock (_lock)
                    {
                        _server = tryServer;
                        _host = _settings.Host;
                        _primaryPort = basePort;
                        _isPrimary = (tryPort == basePort);
                        _server.IsPrimary = _isPrimary;
                    }

                    if (_isPrimary)
                        _logger.Info($"ReSharper MCP primary server started on {tryServer.DisplayUrl}");
                    else
                        _logger.Info($"ReSharper MCP peer server started on {tryServer.DisplayUrl} (primary on 127.0.0.1:{basePort})");

                    return;
                }
                catch (Exception ex)
                {
                    tryServer.Stop();
                    if (attempt == MaxPortAttempts - 1)
                        _logger.Error(ex, $"Failed to bind any port in range {basePort}-{tryPort} for MCP server");
                    else
                        _logger.Info($"Port {tryPort} unavailable, trying next...");
                }
            }
        }

        private McpHttpServer CreateServer(string host, int port, McpSettings settings)
        {
            return new McpHttpServer(host, port, settings, _logger, ApplySettings, _refreshCoordinator);
        }

        private JObject ApplySettings(McpSettings next)
        {
            next = McpSettingsStore.Normalize(next, useEnvironmentPort: false);

            lock (_lock)
            {
                if (_server == null)
                {
                    try
                    {
                        var initialServer = CreateServer(next.Host, next.Port, next);
                        initialServer.Start();
                        initialServer.IsPrimary = true;
                        _server = initialServer;
                        _settings = next.Clone();
                        _host = next.Host;
                        _primaryPort = next.Port;
                        _isPrimary = true;
                        McpSettingsStore.Save(_settings);
                        return ApplyResult(ok: true, message: $"MCP server started on {initialServer.DisplayUrl}");
                    }
                    catch (Exception ex)
                    {
                        return ApplyResult(ok: false, message: ex.Message);
                    }
                }

                var oldServer = _server;
                var endpointChanged =
                    !string.Equals(oldServer.Host, next.Host, StringComparison.OrdinalIgnoreCase) ||
                    oldServer.Port != next.Port;

                if (!endpointChanged)
                {
                    _settings = next.Clone();
                    oldServer.UpdateSettings(_settings);
                    McpSettingsStore.Save(_settings);
                    return ApplyResult(ok: true, message: "MCP settings applied.");
                }

                McpHttpServer newServer = null;
                var stoppedOldFirst = oldServer.Port == next.Port;

                try
                {
                    if (stoppedOldFirst)
                        oldServer.Stop();

                    newServer = CreateServer(next.Host, next.Port, next);
                    oldServer.TransferRegistrationsTo(newServer);
                    newServer.Start();
                    newServer.IsPrimary = true;

                    _server = newServer;
                    _settings = next.Clone();
                    _host = next.Host;
                    _primaryPort = next.Port;
                    _isPrimary = true;
                    McpSettingsStore.Save(_settings);

                    if (!stoppedOldFirst)
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            Thread.Sleep(500);
                            oldServer.Stop();
                        });
                    }

                    _logger.Info($"Applied MCP listener settings: {newServer.DisplayUrl}");
                    return ApplyResult(ok: true, message: $"MCP listener moved to {newServer.DisplayUrl}");
                }
                catch (Exception ex)
                {
                    try { newServer?.Stop(); } catch { }

                    if (stoppedOldFirst)
                    {
                        try { oldServer.Start(); }
                        catch (Exception restartEx)
                        {
                            _logger.Error(restartEx, "Failed to restore previous MCP listener after settings apply failed");
                        }
                    }

                    _logger.Warn($"Failed to apply MCP listener settings: {ex.Message}");
                    return ApplyResult(ok: false, message: ex.Message);
                }
            }
        }

        private static JObject ApplyResult(bool ok, string message)
        {
            return new JObject
            {
                ["ok"] = ok,
                ["message"] = message
            };
        }

        private void NotifyPrimary(string method, string solutionName, string solutionPath, List<ToolDefinition> tools)
        {
            try
            {
                McpHttpServer server;
                int primaryPort;
                lock (_lock)
                {
                    server = _server;
                    primaryPort = _primaryPort;
                }

                if (server == null)
                    return;

                var toolsArray = new JArray();
                foreach (var tool in tools)
                {
                    toolsArray.Add(new JObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["inputSchema"] = JToken.FromObject(tool.InputSchema)
                    });
                }

                var request = new JsonRpcRequest
                {
                    Id = 1,
                    Method = method,
                    Params = new JObject
                    {
                        ["port"] = server.Port,
                        ["solutionName"] = solutionName,
                        ["solutionPath"] = solutionPath,
                        ["tools"] = toolsArray
                    }
                };

                SendToPrimary(request, primaryPort);
                _logger.Info($"Registered solution '{solutionName}' with primary server on port {primaryPort}");
            }
            catch (Exception ex)
            {
                _logger.Warn($"Failed to register with primary MCP server: {ex.Message}");
            }
        }

        private void NotifyPrimaryDeregister(string solutionPath)
        {
            try
            {
                int primaryPort;
                lock (_lock)
                {
                    primaryPort = _primaryPort;
                }

                var request = new JsonRpcRequest
                {
                    Id = 1,
                    Method = "internal/deregister",
                    Params = new JObject
                    {
                        ["solutionPath"] = solutionPath
                    }
                };

                SendToPrimary(request, primaryPort);
                _logger.Info("Deregistered solution from primary MCP server");
            }
            catch (Exception ex)
            {
                _logger.Warn($"Failed to deregister from primary MCP server: {ex.Message}");
            }
        }

        private static void SendToPrimary(JsonRpcRequest request, int primaryPort)
        {
            var json = JsonConvert.SerializeObject(request);
            var url = $"http://127.0.0.1:{primaryPort}/";

            var webRequest = (HttpWebRequest)WebRequest.Create(url);
            webRequest.Method = "POST";
            webRequest.ContentType = "application/json";
            webRequest.Timeout = 5000;

            var bytes = Encoding.UTF8.GetBytes(json);
            webRequest.ContentLength = bytes.Length;
            using (var stream = webRequest.GetRequestStream())
                stream.Write(bytes, 0, bytes.Length);

            using (var response = (HttpWebResponse)webRequest.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                reader.ReadToEnd();
        }

        private void WatchdogPing()
        {
            McpHttpServer server;
            bool isPrimary;
            int primaryPort;
            lock (_lock)
            {
                server = _server;
                isPrimary = _isPrimary;
                primaryPort = _primaryPort;
            }

            if (server == null) return;

            if (!isPrimary)
            {
                TryPromoteToPrimary();
                return;
            }

            try
            {
                PingServer(server.Port);
            }
            catch (Exception ex)
            {
                _logger.Warn($"MCP server health check failed: {ex.Message} — triggering restart");
                server.Restart();
            }
        }

        private void TryPromoteToPrimary()
        {
            int primaryPort;
            string host;
            McpSettings settings;
            lock (_lock)
            {
                primaryPort = _primaryPort;
                host = _host;
                settings = _settings.Clone();
            }

            try
            {
                PingServer(primaryPort);
            }
            catch
            {
                _logger.Info($"Primary on port {primaryPort} is unreachable — attempting to take over");

                try
                {
                    var newServer = CreateServer(host, primaryPort, settings);
                    newServer.Start();
                    newServer.IsPrimary = true;

                    lock (_lock)
                    {
                        var oldServer = _server;
                        oldServer.TransferRegistrationsTo(newServer);

                        _server = newServer;
                        _isPrimary = true;

                        oldServer.Stop();
                        _logger.Info($"Promoted to primary on port {primaryPort} (was peer on {oldServer.Port})");
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Failed to take over primary port {primaryPort}: {ex.Message}");
                }
            }
        }

        private static void PingServer(int port)
        {
            var url = $"http://127.0.0.1:{port}/";
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Timeout = 5000;

            var body = Encoding.UTF8.GetBytes(
                "{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"internal/status\",\"params\":{}}");
            request.ContentLength = body.Length;
            using (var stream = request.GetRequestStream())
                stream.Write(body, 0, body.Length);

            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                reader.ReadToEnd();
        }
    }
}
