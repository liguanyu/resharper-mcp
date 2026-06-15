using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using JetBrains.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ReSharperMcp.Protocol;

namespace ReSharperMcp
{
    public class McpHttpServer
    {
        private volatile HttpListener _listener;
        private readonly ILogger _logger;
        private readonly object _lock = new object();
        private readonly Dictionary<string, SolutionRegistration> _solutions = new Dictionary<string, SolutionRegistration>();
        private readonly Dictionary<string, PeerRegistration> _peers = new Dictionary<string, PeerRegistration>();
        private readonly string _sessionId;
        private readonly Func<McpSettings, JObject> _applySettings;
        private readonly McpRefreshCoordinator _refreshCoordinator;
        private Thread _listenerThread;
        private volatile bool _running;
        private McpSettings _settings;

        public int Port { get; }
        public string Host { get; }
        public bool IsPrimary { get; set; }

        internal McpHttpServer(string host, int port, McpSettings settings, ILogger logger,
            Func<McpSettings, JObject> applySettings, McpRefreshCoordinator refreshCoordinator)
        {
            Host = string.IsNullOrWhiteSpace(host) ? McpSettings.DefaultHost : host.Trim();
            Port = port;
            _settings = (settings ?? new McpSettings()).Clone();
            _logger = logger;
            _applySettings = applySettings;
            _refreshCoordinator = refreshCoordinator;
            _sessionId = Guid.NewGuid().ToString("N");
            _listener = new HttpListener();
            _listener.Prefixes.Add(BuildPrefix(Host, Port));
        }

        public void UpdateSettings(McpSettings settings)
        {
            lock (_lock)
            {
                _settings = (settings ?? new McpSettings()).Clone();
            }
        }

        public void RegisterSolution(string solutionName, string solutionPath,
            List<ToolDefinition> tools, Dictionary<string, Func<JObject, object>> handlers)
        {
            lock (_lock)
            {
                _solutions[solutionPath] = new SolutionRegistration
                {
                    Name = solutionName,
                    Path = solutionPath,
                    Tools = tools,
                    ToolHandlers = handlers
                };
            }
        }

        public void UnregisterSolution(string solutionPath)
        {
            lock (_lock)
            {
                _solutions.Remove(solutionPath);
            }
        }

        /// <summary>
        /// Copies all local solution registrations to another server instance.
        /// Used when a peer promotes itself to primary.
        /// </summary>
        public void TransferRegistrationsTo(McpHttpServer target)
        {
            lock (_lock)
            {
                foreach (var kvp in _solutions)
                {
                    var s = kvp.Value;
                    target.RegisterSolution(s.Name, s.Path, s.Tools, s.ToolHandlers);
                }
            }
        }

        public void Start()
        {
            _running = true;
            _listener.Start();
            _listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "ReSharperMcp-HttpListener"
            };
            _listenerThread.Start();
            _logger.Info($"ReSharper MCP server listening on {DisplayUrl}");
        }

        public void Stop()
        {
            _running = false;
            try
            {
                _listener.Stop();
            }
            catch (Exception)
            {
                // Ignore errors during shutdown
            }
        }

        public void Restart()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    _logger.Info("Restarting MCP HTTP listener...");

                    // Signal the listen loop to stop and tear down the old listener
                    _running = false;
                    try { _listener.Stop(); } catch { }

                    // Wait for the old listener thread to actually exit (avoids two threads
                    // calling GetContext on the same listener after _running goes back to true)
                    var oldThread = _listenerThread;
                    if (oldThread != null && oldThread.IsAlive)
                        oldThread.Join(TimeSpan.FromSeconds(5));

                    var newListener = new HttpListener();
                    newListener.Prefixes.Add(BuildPrefix(Host, Port));
                    newListener.Start();
                    _listener = newListener;
                    _running = true;

                    _listenerThread = new Thread(ListenLoop)
                    {
                        IsBackground = true,
                        Name = "ReSharperMcp-HttpListener"
                    };
                    _listenerThread.Start();

                    _logger.Info($"MCP HTTP listener restarted on {DisplayUrl}");
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to restart MCP HTTP listener");
                }
            });
        }

        private void ListenLoop()
        {
            int consecutiveErrors = 0;

            while (_running)
            {
                try
                {
                    var context = _listener.GetContext();
                    consecutiveErrors = 0;
                    ThreadPool.QueueUserWorkItem(_ => HandleRequest(context));
                }
                catch (HttpListenerException) when (!_running)
                {
                    break;
                }
                catch (ObjectDisposedException) when (!_running)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!_running) break;

                    consecutiveErrors++;
                    _logger.Error(ex, $"Error accepting HTTP connection (consecutive: {consecutiveErrors})");

                    if (consecutiveErrors >= 3)
                    {
                        _logger.Warn("HttpListener appears broken — attempting in-place recovery");
                        if (TryRecoverListener())
                        {
                            consecutiveErrors = 0;
                        }
                        else
                        {
                            // Back off before retrying to avoid tight spin
                            Thread.Sleep(5000);
                        }
                    }
                    else
                    {
                        // Brief pause to avoid tight spin on transient errors
                        Thread.Sleep(200);
                    }
                }
            }
        }

        /// <summary>
        /// Attempts to recreate the HttpListener in-place when it enters an unrecoverable state.
        /// Called from the listen loop after consecutive failures.
        /// </summary>
        private bool TryRecoverListener()
        {
            try
            {
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }

                Thread.Sleep(500);

                var newListener = new HttpListener();
                newListener.Prefixes.Add(BuildPrefix(Host, Port));
                newListener.Start();
                _listener = newListener;

                _logger.Info($"HttpListener recovered on {DisplayUrl}");
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to recover HttpListener");
                return false;
            }
        }

        private void HandleRequest(HttpListenerContext context)
        {
            try
            {
                // CORS headers — support GET, POST, DELETE for Streamable HTTP transport
                context.Response.Headers.Add("Access-Control-Allow-Origin", "*");
                context.Response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, DELETE, OPTIONS");
                context.Response.Headers.Add("Access-Control-Allow-Headers", "Content-Type, Accept, Mcp-Session-Id");
                context.Response.Headers.Add("Access-Control-Expose-Headers", "Mcp-Session-Id");

                if (context.Request.HttpMethod == "OPTIONS")
                {
                    context.Response.StatusCode = 204;
                    context.Response.Close();
                    return;
                }

                // Validate session ID if the client provides one — reject mismatches with 404 per spec
                var clientSessionId = context.Request.Headers["Mcp-Session-Id"];
                if (clientSessionId != null && clientSessionId != _sessionId)
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    return;
                }

                // Attach session ID to all non-OPTIONS responses
                context.Response.Headers.Add("Mcp-Session-Id", _sessionId);

                switch (context.Request.HttpMethod)
                {
                    case "POST":
                        HandlePost(context);
                        break;
                    case "GET":
                        HandleGetSse(context);
                        break;
                    case "DELETE":
                        HandleDeleteSession(context);
                        break;
                    default:
                        context.Response.StatusCode = 405;
                        context.Response.Headers.Add("Allow", "GET, POST, DELETE, OPTIONS");
                        context.Response.Close();
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error handling MCP request");
                try
                {
                    context.Response.StatusCode = 500;
                    context.Response.Close();
                }
                catch
                {
                    // Ignore
                }
            }
        }

        private void HandlePost(HttpListenerContext context)
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            _logger.Verbose($"MCP request: {body}");

            var request = JsonConvert.DeserializeObject<JsonRpcRequest>(body);

            // JSON-RPC notifications have no id — respond with 202 Accepted, no body
            if (request.Id == null && request.Method != null)
            {
                ProcessRequest(request); // still process for side effects
                context.Response.StatusCode = 202;
                context.Response.Close();
                return;
            }

            var response = ProcessRequest(request);
            var responseJson = JsonConvert.SerializeObject(response, Formatting.None,
                new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

            _logger.Verbose($"MCP response: {responseJson}");

            var responseBytes = Encoding.UTF8.GetBytes(responseJson);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = responseBytes.Length;
            context.Response.OutputStream.Write(responseBytes, 0, responseBytes.Length);
            context.Response.Close();
        }

        /// <summary>
        /// Streamable HTTP: GET opens an SSE stream for server-to-client notifications.
        /// We don't currently push server-initiated messages, but keep the stream alive
        /// so clients that probe with GET see a valid SSE endpoint.
        /// </summary>
        private void HandleGetSse(HttpListenerContext context)
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.Add("Cache-Control", "no-cache");
            context.Response.StatusCode = 200;

            try
            {
                using (var writer = new StreamWriter(context.Response.OutputStream, new UTF8Encoding(false)))
                {
                    writer.AutoFlush = true;

                    // Initial SSE comment to confirm the connection is established
                    writer.Write(": connected\n\n");

                    // Keep-alive loop until server stops or client disconnects
                    while (_running)
                    {
                        Thread.Sleep(15000);
                        try
                        {
                            writer.Write(": keepalive\n\n");
                        }
                        catch
                        {
                            break; // Client disconnected
                        }
                    }
                }
            }
            catch
            {
                // Client disconnected or stream error — expected
            }
            finally
            {
                try { context.Response.Close(); } catch { /* already closed */ }
            }
        }

        /// <summary>
        /// Streamable HTTP: DELETE terminates the session.
        /// We don't track per-session state, so just acknowledge.
        /// </summary>
        private void HandleDeleteSession(HttpListenerContext context)
        {
            context.Response.StatusCode = 200;
            context.Response.Close();
        }

        private JsonRpcResponse ProcessRequest(JsonRpcRequest request)
        {
            if (!IsControlMethod(request.Method) && !IsServerEnabled())
            {
                if (request.Method == "tools/list")
                {
                    return new JsonRpcResponse
                    {
                        Id = request.Id,
                        Result = new ToolsListResult()
                    };
                }

                if (request.Method == "tools/call")
                    return ToolError(request, "ReSharper MCP server is disabled in settings.");
            }

            switch (request.Method)
            {
                case "initialize":
                    // Negotiate protocol version — accept older clients for backwards compatibility
                    var clientVersion = request.Params?["protocolVersion"]?.ToString();
                    var negotiatedVersion = "2025-03-26";
                    if (clientVersion == "2024-11-05")
                        negotiatedVersion = "2024-11-05";
                    return new JsonRpcResponse
                    {
                        Id = request.Id,
                        Result = new InitializeResult { ProtocolVersion = negotiatedVersion }
                    };

                case "notifications/initialized":
                    return new JsonRpcResponse
                    {
                        Id = request.Id,
                        Result = new JObject()
                    };

                case "tools/list":
                    return HandleToolsList(request);

                case "tools/call":
                    return HandleToolCall(request);

                case "internal/register":
                    return HandlePeerRegister(request);

                case "internal/deregister":
                    return HandlePeerDeregister(request);

                case "internal/status":
                    return HandleInternalStatus(request);

                case "internal/config":
                    return HandleInternalConfig(request);

                case "internal/apply_config":
                    return HandleInternalApplyConfig(request);

                case "internal/restart":
                    return HandleInternalRestart(request);

                case "internal/refresh/pending":
                    return HandleInternalRefreshPending(request);

                case "internal/refresh/ack":
                    return HandleInternalRefreshAck(request);

                default:
                    return new JsonRpcResponse
                    {
                        Id = request.Id,
                        Error = new JsonRpcError
                        {
                            Code = -32601,
                            Message = $"Method not found: {request.Method}"
                        }
                    };
            }
        }

        private JsonRpcResponse HandleToolsList(JsonRpcRequest request)
        {
            var tools = new List<ToolDefinition>();

            lock (_lock)
            {
                var disabledTools = _settings.DisabledToolSet();
                // Collect unique tools across all local solutions (they register the same set)
                var seen = new HashSet<string>();
                foreach (var solution in _solutions.Values)
                {
                    foreach (var tool in solution.Tools)
                    {
                        if (!disabledTools.Contains(tool.Name) && seen.Add(tool.Name))
                            tools.Add(tool);
                    }
                }

                // If no local solutions but we have peers, use peer tool info
                if (tools.Count == 0 && _peers.Count > 0)
                {
                    foreach (var peer in _peers.Values)
                    {
                        foreach (var tool in peer.Tools)
                        {
                            if (!disabledTools.Contains(tool.Name) && seen.Add(tool.Name))
                                tools.Add(tool);
                        }
                    }
                }
            }

            // Add solutionName as an optional parameter to each tool's schema
            var enriched = tools.Select(AddSolutionNameParam).ToList();

            // Prepend the list_solutions meta-tool
            enriched.Insert(0, new ToolDefinition
            {
                Name = "list_solutions",
                Description =
                    "List all currently open solutions in Rider. " +
                    "Use this to discover available solution names when multiple solutions are open.",
                InputSchema = new
                {
                    type = "object",
                    properties = new { },
                    required = new string[0]
                }
            });

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new ToolsListResult { Tools = enriched }
            };
        }

        private static ToolDefinition AddSolutionNameParam(ToolDefinition original)
        {
            var schema = JObject.FromObject(original.InputSchema);
            var props = schema["properties"] as JObject ?? new JObject();
            props["solutionName"] = JObject.FromObject(new
            {
                type = "string",
                description =
                    "Target solution name (e.g. 'MyProject'), a unique path segment (e.g. 'my-repo'), or full path. " +
                    "Optional when only one solution is open. " +
                    "Required when multiple solutions are open — use list_solutions to see available names and uniquePathSegment hints."
            });
            schema["properties"] = props;

            return new ToolDefinition
            {
                Name = original.Name,
                Description = original.Description,
                InputSchema = schema
            };
        }

        private List<ToolDefinition> CollectAllTools(bool includeDisabled)
        {
            var tools = new List<ToolDefinition>();

            lock (_lock)
            {
                var disabledTools = _settings.DisabledToolSet();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var solution in _solutions.Values)
                {
                    foreach (var tool in solution.Tools)
                    {
                        if ((includeDisabled || !disabledTools.Contains(tool.Name)) && seen.Add(tool.Name))
                            tools.Add(tool);
                    }
                }

                if (tools.Count == 0 && _peers.Count > 0)
                {
                    foreach (var peer in _peers.Values)
                    {
                        foreach (var tool in peer.Tools)
                        {
                            if ((includeDisabled || !disabledTools.Contains(tool.Name)) && seen.Add(tool.Name))
                                tools.Add(tool);
                        }
                    }
                }
            }

            tools.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return tools;
        }

        private bool IsServerEnabled()
        {
            lock (_lock)
            {
                return _settings.ServerEnabled;
            }
        }

        private bool IsToolDisabled(string toolName)
        {
            if (string.IsNullOrEmpty(toolName))
                return false;

            lock (_lock)
            {
                return _settings.DisabledToolSet().Contains(toolName);
            }
        }

        private static bool IsControlMethod(string method)
        {
            return method != null && method.StartsWith("internal/", StringComparison.OrdinalIgnoreCase);
        }

        private static int CountEnabledTools(List<ToolDefinition> tools, HashSet<string> disabledTools)
        {
            if (tools == null || tools.Count == 0)
                return 0;

            var count = 0;
            foreach (var tool in tools)
            {
                if (tool?.Name != null && !disabledTools.Contains(tool.Name))
                    count++;
            }
            return count;
        }

        private JsonRpcResponse HandleToolCall(JsonRpcRequest request)
        {
            var toolName = request.Params?["name"]?.ToString();
            var arguments = request.Params?["arguments"] as JObject ?? new JObject();

            if (toolName == "list_solutions")
                return HandleListSolutions(request);

            if (IsToolDisabled(toolName))
                return ToolError(request, $"Tool '{toolName}' is disabled in ReSharper MCP settings.");

            // Extract and remove solutionName before passing to the tool handler
            var solutionName = arguments["solutionName"]?.ToString();
            arguments.Remove("solutionName");

            // Resolve the target solution under lock, then execute outside lock
            Func<JObject, object> localHandler = null;
            int peerPort = 0;

            lock (_lock)
            {
                // Collect all known solutions (local + peers)
                var all = new List<SolutionTarget>();

                foreach (var s in _solutions.Values)
                    all.Add(new SolutionTarget { Name = s.Name, Path = s.Path, IsLocal = true });

                foreach (var p in _peers.Values)
                    all.Add(new SolutionTarget { Name = p.SolutionName, Path = p.SolutionPath, IsLocal = false, PeerPort = p.Port });

                if (all.Count == 0)
                    return ToolError(request, "No solutions are currently open in Rider.");

                SolutionTarget target;

                if (solutionName != null)
                {
                    // 1. Try exact name or path match
                    var matches = all
                        .Where(s => s.Name.Equals(solutionName, StringComparison.OrdinalIgnoreCase)
                                    || s.Path.Equals(solutionName, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    // 2. If ambiguous or no match, try path-segment matching
                    if (matches.Count != 1)
                    {
                        var segmentMatches = all
                            .Where(s => PathContainsSegment(s.Path, solutionName))
                            .ToList();

                        if (segmentMatches.Count == 1)
                        {
                            // Path-segment uniquely identifies a solution
                            matches = segmentMatches;
                        }
                        else if (matches.Count == 0 && segmentMatches.Count > 0)
                        {
                            // No exact matches — use segment matches (may still be ambiguous)
                            matches = segmentMatches;
                        }
                    }

                    if (matches.Count == 0)
                    {
                        var available = string.Join(", ", all.Select(s => $"'{s.Name}'"));
                        return ToolError(request,
                            $"Solution '{solutionName}' not found. Available solutions: {available}");
                    }

                    if (matches.Count > 1)
                    {
                        var disambiguators = ComputeDisambiguators(
                            all.Select(s => new NameAndPath { Name = s.Name, Path = s.Path }).ToList());
                        var available = string.Join("\n",
                            matches.Select(s =>
                            {
                                var hint = disambiguators.TryGetValue(s.Path, out var h) ? h : null;
                                var hintText = hint != null ? $" — use solutionName: \"{hint}\"" : "";
                                return $"  - {s.Name} ({s.Path}){hintText}";
                            }));
                        return ToolError(request,
                            $"Ambiguous solution name '{solutionName}'. Matches:\n{available}");
                    }

                    target = matches[0];
                }
                else if (all.Count == 1)
                {
                    target = all[0];
                }
                else
                {
                    var available = string.Join("\n",
                        all.Select(s => $"  - {s.Name} ({s.Path})"));
                    return ToolError(request,
                        "Multiple solutions are open. Specify 'solutionName' in the arguments.\n" +
                        $"Available solutions:\n{available}");
                }

                if (target.IsLocal)
                {
                    var localSolution = _solutions[target.Path];
                    if (!localSolution.ToolHandlers.TryGetValue(toolName, out localHandler))
                        return ToolError(request, $"Unknown tool: {toolName}");
                }
                else
                {
                    peerPort = target.PeerPort;
                }
            }

            // Execute outside lock
            if (peerPort > 0)
                return ProxyToPeer(request, peerPort, toolName, arguments);

            try
            {
                var result = localHandler(arguments);
                var text = result is string s ? s : JsonConvert.SerializeObject(result, Formatting.Indented);
                return new JsonRpcResponse
                {
                    Id = request.Id,
                    Result = new CallToolResult
                    {
                        Content = { new ContentBlock { Text = text } }
                    }
                };
            }
            catch (Exception ex)
            {
                return ToolError(request, $"Error: {ex.Message}");
            }
        }

        private JsonRpcResponse ProxyToPeer(JsonRpcRequest originalRequest, int peerPort, string toolName, JObject arguments)
        {
            try
            {
                var peerRequest = new JsonRpcRequest
                {
                    Id = originalRequest.Id,
                    Method = "tools/call",
                    Params = new JObject
                    {
                        ["name"] = toolName,
                        ["arguments"] = arguments
                    }
                };

                var json = JsonConvert.SerializeObject(peerRequest);
                var url = $"http://127.0.0.1:{peerPort}/";

                var webRequest = (HttpWebRequest)WebRequest.Create(url);
                webRequest.Method = "POST";
                webRequest.ContentType = "application/json";
                webRequest.Timeout = 130000; // slightly more than tool timeout

                var bytes = Encoding.UTF8.GetBytes(json);
                webRequest.ContentLength = bytes.Length;
                using (var stream = webRequest.GetRequestStream())
                    stream.Write(bytes, 0, bytes.Length);

                using (var response = (HttpWebResponse)webRequest.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var responseJson = reader.ReadToEnd();
                    return JsonConvert.DeserializeObject<JsonRpcResponse>(responseJson);
                }
            }
            catch (WebException ex)
            {
                // Peer is unreachable — remove stale registration
                lock (_lock)
                {
                    var staleKey = _peers.FirstOrDefault(p => p.Value.Port == peerPort).Key;
                    if (staleKey != null)
                    {
                        _logger.Warn($"Removing unreachable peer on port {peerPort}");
                        _peers.Remove(staleKey);
                    }
                }

                return ToolError(originalRequest,
                    $"Solution is no longer available (peer on port {peerPort} is unreachable: {ex.Message})");
            }
            catch (Exception ex)
            {
                return ToolError(originalRequest, $"Error proxying to peer: {ex.Message}");
            }
        }

        private JsonRpcResponse HandleListSolutions(JsonRpcRequest request)
        {
            var solutionObjects = new JArray();

            lock (_lock)
            {
                var allEntries = new List<NameAndPath>();
                var disabledTools = _settings.DisabledToolSet();

                foreach (var s in _solutions.Values)
                    allEntries.Add(new NameAndPath { Name = s.Name, Path = s.Path });
                foreach (var p in _peers.Values)
                    allEntries.Add(new NameAndPath { Name = p.SolutionName, Path = p.SolutionPath });

                var disambiguators = ComputeDisambiguators(allEntries);

                foreach (var s in _solutions.Values)
                {
                    var obj = new JObject
                    {
                        ["name"] = s.Name,
                        ["path"] = s.Path,
                        ["toolCount"] = CountEnabledTools(s.Tools, disabledTools)
                    };
                    if (disambiguators.TryGetValue(s.Path, out var hint))
                        obj["uniquePathSegment"] = hint;
                    solutionObjects.Add(obj);
                }

                foreach (var p in _peers.Values)
                {
                    var obj = new JObject
                    {
                        ["name"] = p.SolutionName,
                        ["path"] = p.SolutionPath,
                        ["toolCount"] = CountEnabledTools(p.Tools, disabledTools)
                    };
                    if (disambiguators.TryGetValue(p.SolutionPath, out var hint))
                        obj["uniquePathSegment"] = hint;
                    solutionObjects.Add(obj);
                }
            }

            var result = new JObject
            {
                ["solutionCount"] = solutionObjects.Count,
                ["solutions"] = solutionObjects
            };

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new CallToolResult
                {
                    Content = { new ContentBlock { Text = result.ToString(Formatting.Indented) } }
                }
            };
        }

        #region Peer registration (internal protocol)

        private JsonRpcResponse HandlePeerRegister(JsonRpcRequest request)
        {
            var port = request.Params?["port"]?.Value<int>() ?? 0;
            var name = request.Params?["solutionName"]?.ToString();
            var path = request.Params?["solutionPath"]?.ToString();
            var toolsToken = request.Params?["tools"] as JArray;

            if (port > 0 && !string.IsNullOrEmpty(path))
            {
                var tools = new List<ToolDefinition>();
                if (toolsToken != null)
                {
                    foreach (var t in toolsToken)
                    {
                        tools.Add(new ToolDefinition
                        {
                            Name = t["name"]?.ToString(),
                            Description = t["description"]?.ToString(),
                            InputSchema = t["inputSchema"]
                        });
                    }
                }

                lock (_lock)
                {
                    _peers[path] = new PeerRegistration
                    {
                        SolutionName = name,
                        SolutionPath = path,
                        Port = port,
                        Tools = tools
                    };
                }

                _logger.Info($"Registered peer solution '{name}' on port {port}");
            }

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject { ["ok"] = true }
            };
        }

        private JsonRpcResponse HandlePeerDeregister(JsonRpcRequest request)
        {
            var path = request.Params?["solutionPath"]?.ToString();

            if (!string.IsNullOrEmpty(path))
            {
                lock (_lock)
                {
                    _peers.Remove(path);
                }

                _logger.Info($"Deregistered peer solution at '{path}'");
            }

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject { ["ok"] = true }
            };
        }

        private JsonRpcResponse HandleInternalStatus(JsonRpcRequest request)
        {
            var solutions = new JArray();
            McpSettings settings;

            lock (_lock)
            {
                settings = _settings.Clone();
                foreach (var s in _solutions.Values)
                {
                    solutions.Add(new JObject
                    {
                        ["name"] = s.Name,
                        ["path"] = s.Path
                    });
                }

                foreach (var p in _peers.Values)
                {
                    solutions.Add(new JObject
                    {
                        ["name"] = p.SolutionName,
                        ["path"] = p.SolutionPath
                    });
                }
            }

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject
                {
                    ["host"] = Host,
                    ["port"] = Port,
                    ["url"] = DisplayUrl,
                    ["role"] = IsPrimary ? "primary" : "peer",
                    ["serverEnabled"] = settings.ServerEnabled,
                    ["settingsPath"] = McpSettingsStore.SettingsPath,
                    ["disabledTools"] = new JArray(settings.DisabledTools ?? new List<string>()),
                    ["solutions"] = solutions
                }
            };
        }

        private JsonRpcResponse HandleInternalConfig(JsonRpcRequest request)
        {
            McpSettings settings;
            var tools = CollectAllTools(includeDisabled: true);

            lock (_lock)
            {
                settings = _settings.Clone();
            }

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject
                {
                    ["host"] = settings.Host,
                    ["port"] = settings.Port,
                    ["serverEnabled"] = settings.ServerEnabled,
                    ["settingsPath"] = McpSettingsStore.SettingsPath,
                    ["disabledTools"] = new JArray(settings.DisabledTools ?? new List<string>()),
                    ["tools"] = JArray.FromObject(tools)
                }
            };
        }

        private JsonRpcResponse HandleInternalApplyConfig(JsonRpcRequest request)
        {
            McpSettings current;
            lock (_lock)
            {
                current = _settings.Clone();
            }

            var next = McpSettingsStore.FromJObject(request.Params, current);
            var result = _applySettings != null
                ? _applySettings(next)
                : new JObject { ["ok"] = false, ["error"] = "Settings apply callback is not available." };

            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = result
            };
        }

        private JsonRpcResponse HandleInternalRestart(JsonRpcRequest request)
        {
            Restart();
            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject { ["ok"] = true }
            };
        }

        private JsonRpcResponse HandleInternalRefreshPending(JsonRpcRequest request)
        {
            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = _refreshCoordinator?.ToPendingJson() ?? new JObject { ["requests"] = new JArray() }
            };
        }

        private JsonRpcResponse HandleInternalRefreshAck(JsonRpcRequest request)
        {
            var requestId = request.Params?["requestId"]?.ToString();
            var ok = request.Params?["ok"]?.Value<bool>() ?? false;
            var message = request.Params?["message"]?.ToString();
            var refreshedPaths = ReadStringArray(request.Params?["refreshedPaths"] as JArray);
            var skippedPaths = ReadStringArray(request.Params?["skippedPaths"] as JArray);

            var ack = _refreshCoordinator?.Ack(requestId, ok, message, refreshedPaths, skippedPaths);
            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new JObject
                {
                    ["ok"] = ack?.FoundRequest == true
                }
            };
        }

        private static List<string> ReadStringArray(JArray array)
        {
            var result = new List<string>();
            if (array == null)
                return result;

            foreach (var item in array)
            {
                var value = item?.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                    result.Add(value.Trim());
            }

            return result;
        }

        #endregion

        /// <summary>
        /// Checks if <paramref name="segment"/> appears as a complete path segment in <paramref name="path"/>.
        /// E.g. "tps-project" matches ".../tps-project/..." but NOT ".../tps-project-dyn/...".
        /// Also supports multi-segment queries like "tps-project/Client".
        /// </summary>
        private static bool PathContainsSegment(string path, string segment)
        {
            var normalized = "/" + path.Replace("\\", "/") + "/";
            var search = "/" + segment.Replace("\\", "/") + "/";
            return normalized.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public string DisplayUrl => $"http://{Host}:{Port}/";

        private static string BuildPrefix(string host, int port)
        {
            if (string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "*", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "+", StringComparison.OrdinalIgnoreCase))
            {
                return $"http://+:{port}/";
            }

            return $"http://{host}:{port}/";
        }

        /// <summary>
        /// For solutions with duplicate names, finds the first parent directory segment
        /// that uniquely identifies each solution. Returns a map of path → unique segment.
        /// </summary>
        private static Dictionary<string, string> ComputeDisambiguators(List<NameAndPath> solutions)
        {
            var result = new Dictionary<string, string>();
            var groups = solutions.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var group in groups)
            {
                var items = group.ToList();
                if (items.Count <= 1) continue;

                foreach (var item in items)
                {
                    var segments = item.Path.Replace("\\", "/").Split('/');
                    // Walk from right to left, skipping the filename
                    for (var i = segments.Length - 2; i >= 0; i--)
                    {
                        var seg = segments[i];
                        if (string.IsNullOrEmpty(seg)) continue;

                        var wrappedSeg = "/" + seg + "/";
                        var matchCount = items.Count(other =>
                            ("/" + other.Path.Replace("\\", "/") + "/")
                                .IndexOf(wrappedSeg, StringComparison.OrdinalIgnoreCase) >= 0);

                        if (matchCount == 1)
                        {
                            result[item.Path] = seg;
                            break;
                        }
                    }
                }
            }

            return result;
        }

        private static JsonRpcResponse ToolError(JsonRpcRequest request, string message)
        {
            return new JsonRpcResponse
            {
                Id = request.Id,
                Result = new CallToolResult
                {
                    IsError = true,
                    Content = { new ContentBlock { Text = message } }
                }
            };
        }
    }

    internal class SolutionRegistration
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public List<ToolDefinition> Tools { get; set; }
        public Dictionary<string, Func<JObject, object>> ToolHandlers { get; set; }
    }

    internal class PeerRegistration
    {
        public string SolutionName { get; set; }
        public string SolutionPath { get; set; }
        public int Port { get; set; }
        public List<ToolDefinition> Tools { get; set; }
    }

    internal class SolutionTarget
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public bool IsLocal { get; set; }
        public int PeerPort { get; set; }
    }

    internal class NameAndPath
    {
        public string Name { get; set; }
        public string Path { get; set; }
    }
}
