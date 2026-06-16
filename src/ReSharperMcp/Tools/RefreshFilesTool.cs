using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.ProjectModel;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    internal class RefreshFilesTool : IMcpTool, IMcpOutOfPsiTool
    {
        private const int DefaultWaitMs = 3000;
        private const int MaxWaitMs = 30000;

        private readonly string _solutionName;
        private readonly string _solutionPath;
        private readonly McpRefreshCoordinator _coordinator;

        public RefreshFilesTool(ISolution solution, string solutionName,
            McpRefreshCoordinator coordinator)
        {
            _solutionName = string.IsNullOrWhiteSpace(solutionName) ? "Unknown" : solutionName;
            _solutionPath = solution.SolutionFilePath?.FullPath ?? "";
            _coordinator = coordinator;
        }

        public string Name => "refresh_files";

        public string Description =>
            "Ask Rider frontend to refresh IntelliJ VFS from disk before running PSI-backed tools. " +
            "Use after an AI assistant edits files that are already part of the Rider/ReSharper solution, " +
            "then call get_diagnostics or find_usages. This does not add newly-created files to the project model; " +
            "for new Unity/C# files, run the appropriate Unity/Rider project sync first. " +
            "If filePaths is omitted, refreshes the current solution directory.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePaths = new
                {
                    type = "array",
                    description = "Optional absolute file or directory paths to refresh. Intended for files already in the solution/project model. Omit to refresh the solution directory.",
                    items = new { type = "string" }
                },
                waitMs = new
                {
                    type = "integer",
                    description = "Maximum time in milliseconds to wait for Rider frontend acknowledgement. Default: 3000, max: 30000."
                }
            },
            required = new string[0]
        };

        public object Execute(JObject arguments)
        {
            var waitMs = ClampWaitMs(arguments["waitMs"]?.Value<int?>() ?? DefaultWaitMs);
            var filePaths = ParseFilePaths(arguments);

            var timeout = TimeSpan.FromMilliseconds(waitMs);
            var request = _coordinator.CreateRequest(_solutionName, _solutionPath, filePaths, timeout);
            var ack = _coordinator.WaitForAck(request, timeout);

            return new RefreshFilesResult(FormatResult(request, ack, waitMs), ack != null && ack.Ok);
        }

        private static int ClampWaitMs(int waitMs)
        {
            if (waitMs < 0)
                return 0;
            if (waitMs > MaxWaitMs)
                return MaxWaitMs;
            return waitMs;
        }

        private static List<string> ParseFilePaths(JObject arguments)
        {
            var paths = new List<string>();
            var array = arguments["filePaths"] as JArray;
            if (array == null)
                return paths;

            foreach (var item in array)
            {
                var path = item?.ToString();
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path.Trim());
            }

            return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string FormatResult(RefreshRequest request, RefreshAck ack, int waitMs)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"refresh_files request: {request.RequestId}");
            sb.AppendLine($"solution: {request.SolutionName}");
            sb.AppendLine($"paths: {request.FilePaths.Count}");

            if (ack == null)
            {
                sb.AppendLine($"status: requested but not confirmed within {waitMs} ms");
                sb.AppendLine("VFS refresh may still be pending. Retry refresh_files or run get_diagnostics after a short delay.");
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine(ack.Ok ? "status: acknowledged" : "status: acknowledged with warnings");
            if (!string.IsNullOrWhiteSpace(ack.Message))
                sb.AppendLine($"message: {ack.Message}");

            if (ack.RefreshedPaths != null && ack.RefreshedPaths.Count > 0)
                sb.AppendLine($"refreshed: {ack.RefreshedPaths.Count}");

            if (ack.SkippedPaths != null && ack.SkippedPaths.Count > 0)
            {
                sb.AppendLine($"skipped: {ack.SkippedPaths.Count}");
                foreach (var path in ack.SkippedPaths.Take(20))
                    sb.AppendLine($"  - {path}");
            }

            sb.AppendLine("Next step: run get_diagnostics or find_usages. Rider daemon/indexing may still settle asynchronously.");
            return sb.ToString().TrimEnd();
        }

        private class RefreshFilesResult : IMcpTextResult, IMcpCommitDocumentsResult
        {
            public RefreshFilesResult(string text, bool commitDocuments)
            {
                Text = text;
                CommitDocuments = commitDocuments;
            }

            public string Text { get; }
            public bool CommitDocuments { get; }
        }
    }
}
