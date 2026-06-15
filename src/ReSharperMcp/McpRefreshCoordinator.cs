using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp
{
    internal class McpRefreshCoordinator
    {
        private readonly object _lock = new object();
        private readonly Dictionary<string, RefreshRequest> _requests =
            new Dictionary<string, RefreshRequest>(StringComparer.OrdinalIgnoreCase);

        public RefreshRequest CreateRequest(string solutionName, string solutionPath,
            IEnumerable<string> filePaths, TimeSpan timeout)
        {
            var now = DateTime.UtcNow;
            var request = new RefreshRequest
            {
                RequestId = Guid.NewGuid().ToString("N"),
                SolutionName = solutionName ?? "Unknown",
                SolutionPath = solutionPath ?? "",
                FilePaths = NormalizePaths(filePaths),
                CreatedUtc = now,
                ExpiresUtc = now.Add(timeout)
            };

            lock (_lock)
            {
                CleanupExpiredLocked(now);
                _requests[request.RequestId] = request;
            }

            return request;
        }

        public List<RefreshRequest> GetPending()
        {
            lock (_lock)
            {
                CleanupExpiredLocked(DateTime.UtcNow);
                return _requests.Values
                    .Where(r => !r.IsCompleted)
                    .Select(r => r.CloneForRead())
                    .ToList();
            }
        }

        public RefreshAckResult Ack(string requestId, bool ok, string message,
            IEnumerable<string> refreshedPaths, IEnumerable<string> skippedPaths)
        {
            if (string.IsNullOrWhiteSpace(requestId))
                return RefreshAckResult.NotFound();

            RefreshRequest request;
            lock (_lock)
            {
                CleanupExpiredLocked(DateTime.UtcNow);
                if (!_requests.TryGetValue(requestId, out request))
                    return RefreshAckResult.NotFound();

                request.Ack = new RefreshAck
                {
                    Ok = ok,
                    Message = message ?? "",
                    RefreshedPaths = NormalizePaths(refreshedPaths),
                    SkippedPaths = NormalizePaths(skippedPaths),
                    CompletedUtc = DateTime.UtcNow
                };
            }

            request.Done.Set();
            return RefreshAckResult.Found();
        }

        public RefreshAck WaitForAck(RefreshRequest request, TimeSpan timeout)
        {
            if (request == null)
                return null;

            request.Done.Wait(timeout);

            lock (_lock)
            {
                RefreshRequest current;
                if (!_requests.TryGetValue(request.RequestId, out current))
                    return null;

                var ack = current.Ack;
                if (ack != null)
                    _requests.Remove(request.RequestId);
                else if (DateTime.UtcNow >= current.ExpiresUtc)
                    _requests.Remove(request.RequestId);

                return ack;
            }
        }

        public JObject ToPendingJson()
        {
            var requests = new JArray();
            foreach (var request in GetPending())
            {
                requests.Add(new JObject
                {
                    ["requestId"] = request.RequestId,
                    ["solutionName"] = request.SolutionName,
                    ["solutionPath"] = request.SolutionPath,
                    ["filePaths"] = new JArray(request.FilePaths),
                    ["createdUtc"] = request.CreatedUtc.ToString("O"),
                    ["expiresUtc"] = request.ExpiresUtc.ToString("O")
                });
            }

            return new JObject
            {
                ["requests"] = requests
            };
        }

        private void CleanupExpiredLocked(DateTime now)
        {
            var expired = _requests
                .Where(kvp => kvp.Value.ExpiresUtc < now)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expired)
                _requests.Remove(key);
        }

        private static List<string> NormalizePaths(IEnumerable<string> paths)
        {
            return (paths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    internal class RefreshRequest
    {
        public string RequestId { get; set; }
        public string SolutionName { get; set; }
        public string SolutionPath { get; set; }
        public List<string> FilePaths { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public ManualResetEventSlim Done { get; } = new ManualResetEventSlim(false);
        public RefreshAck Ack { get; set; }
        public bool IsCompleted => Ack != null;

        public RefreshRequest CloneForRead()
        {
            return new RefreshRequest
            {
                RequestId = RequestId,
                SolutionName = SolutionName,
                SolutionPath = SolutionPath,
                FilePaths = new List<string>(FilePaths ?? new List<string>()),
                CreatedUtc = CreatedUtc,
                ExpiresUtc = ExpiresUtc,
                Ack = Ack
            };
        }
    }

    internal class RefreshAck
    {
        public bool Ok { get; set; }
        public string Message { get; set; }
        public List<string> RefreshedPaths { get; set; }
        public List<string> SkippedPaths { get; set; }
        public DateTime CompletedUtc { get; set; }
    }

    internal class RefreshAckResult
    {
        public bool FoundRequest { get; private set; }

        public static RefreshAckResult Found()
        {
            return new RefreshAckResult { FoundRequest = true };
        }

        public static RefreshAckResult NotFound()
        {
            return new RefreshAckResult { FoundRequest = false };
        }
    }
}
