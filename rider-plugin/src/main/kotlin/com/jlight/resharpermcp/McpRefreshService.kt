package com.jlight.resharpermcp

import com.google.gson.JsonArray
import com.google.gson.JsonObject
import com.google.gson.JsonParser
import com.intellij.openapi.Disposable
import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.fileEditor.FileDocumentManager
import com.intellij.openapi.project.DumbAware
import com.intellij.openapi.project.Project
import com.intellij.openapi.startup.StartupActivity
import com.intellij.openapi.vfs.LocalFileSystem
import com.intellij.openapi.vfs.VfsUtil
import com.intellij.openapi.vfs.VirtualFile
import com.intellij.util.concurrency.AppExecutorUtil
import java.nio.file.Files
import java.nio.file.Path
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

class McpRefreshStartupActivity : StartupActivity, DumbAware {
    override fun runActivity(project: Project) {
        project.getService(McpRefreshService::class.java).start()
    }
}

class McpRefreshService(private val project: Project) : Disposable {
    companion object {
        private const val POLL_INTERVAL_SECONDS = 1L
        private const val PORT_SCAN_COUNT = 10
    }

    @Volatile private var pollFuture: ScheduledFuture<*>? = null
    private val handledRequests = ConcurrentHashMap.newKeySet<String>()

    fun start() {
        if (pollFuture != null) return

        pollFuture = AppExecutorUtil.getAppScheduledExecutorService()
            .scheduleWithFixedDelay(::pollSafely, 1, POLL_INTERVAL_SECONDS, TimeUnit.SECONDS)
    }

    override fun dispose() {
        pollFuture?.cancel(false)
    }

    private fun pollSafely() {
        try {
            poll()
        } catch (_: Exception) {
            // Best-effort bridge. Status bar polling reports backend availability.
        }
    }

    private fun poll() {
        val settings = McpSettingsStore.load()
        for (offset in 0 until PORT_SCAN_COUNT) {
            val port = settings.port + offset
            val response = try {
                McpBackendClient.post(
                    port,
                    """{"jsonrpc":"2.0","id":1,"method":"internal/refresh/pending","params":{}}""",
                    connectTimeoutMs = 300,
                    readTimeoutMs = 1000
                )
            } catch (_: Exception) {
                null
            } ?: continue

            parseRequests(response)
                .filter { it.requestId.isNotBlank() }
                .filter { handledRequests.add(it.requestId) }
                .filter { isForProject(it) }
                .forEach { request ->
                    val result = refresh(request)
                    ack(port, request.requestId, result)
                }
        }
    }

    private fun parseRequests(json: String): List<RefreshRequestDto> {
        return try {
            val root = JsonParser.parseString(json).asJsonObject
            val result = root.getAsJsonObject("result") ?: return emptyList()
            val requests = result.getAsJsonArray("requests") ?: return emptyList()
            requests.mapNotNull { item ->
                val obj = item.asJsonObject
                RefreshRequestDto(
                    requestId = obj.get("requestId")?.asString ?: return@mapNotNull null,
                    solutionPath = obj.get("solutionPath")?.asString ?: "",
                    filePaths = obj.getAsJsonArray("filePaths")?.mapNotNull { it.asString } ?: emptyList()
                )
            }
        } catch (_: Exception) {
            emptyList()
        }
    }

    private fun isForProject(request: RefreshRequestDto): Boolean {
        val basePath = project.basePath?.let { toPathOrNull(it) } ?: return true

        val solutionPath = toPathOrNull(request.solutionPath)
        if (solutionPath != null) {
            val solutionRoot = if (solutionPath.fileName?.toString()?.endsWith(".sln", ignoreCase = true) == true) {
                solutionPath.parent ?: solutionPath
            } else {
                solutionPath
            }
            if (isSameOrChild(basePath, solutionRoot) || isSameOrChild(solutionRoot, basePath)) {
                return true
            }
        }

        return request.filePaths.any { raw ->
            val path = toPathOrNull(raw) ?: return@any false
            isSameOrChild(path, basePath) || isSameOrChild(basePath, path)
        }
    }

    private fun refresh(request: RefreshRequestDto): RefreshResultDto {
        val paths = request.filePaths.ifEmpty {
            val solutionPath = toPathOrNull(request.solutionPath)
            listOfNotNull(solutionPath?.parent?.toString() ?: project.basePath)
        }

        val refreshedPaths = mutableListOf<String>()
        val skippedPaths = mutableListOf<String>()
        val virtualFiles = mutableListOf<VirtualFile>()
        val reloadFiles = mutableListOf<VirtualFile>()
        val fileDocumentManager = FileDocumentManager.getInstance()
        val localFileSystem = LocalFileSystem.getInstance()

        for (rawPath in paths) {
            val path = toPathOrNull(rawPath)
            if (path == null) {
                skippedPaths.add("$rawPath (invalid path)")
                continue
            }

            if (!Files.exists(path)) {
                skippedPaths.add("$path (missing on disk)")
                continue
            }

            val virtualFile = localFileSystem.refreshAndFindFileByIoFile(path.toFile())
            if (virtualFile == null) {
                skippedPaths.add("$path (not found in VFS)")
                continue
            }

            virtualFiles.add(virtualFile)
            refreshedPaths.add(path.toString())

            if (!virtualFile.isDirectory) {
                val document = fileDocumentManager.getCachedDocument(virtualFile)
                if (document != null && fileDocumentManager.isDocumentUnsaved(document)) {
                    skippedPaths.add("$path (unsaved in Rider)")
                } else {
                    reloadFiles.add(virtualFile)
                }
            }
        }

        if (virtualFiles.isNotEmpty()) {
            VfsUtil.markDirtyAndRefresh(false, true, true, *virtualFiles.toTypedArray())
        }

        if (reloadFiles.isNotEmpty()) {
            reloadDocuments(reloadFiles)
        }

        val ok = refreshedPaths.isNotEmpty() && skippedPaths.none { it.endsWith("(unsaved in Rider)") }
        val message = if (refreshedPaths.isEmpty()) {
            "No files were refreshed."
        } else if (skippedPaths.isEmpty()) {
            "VFS refresh completed."
        } else {
            "VFS refresh completed with skipped paths."
        }

        return RefreshResultDto(ok, message, refreshedPaths, skippedPaths)
    }

    private fun reloadDocuments(files: List<VirtualFile>) {
        val app = ApplicationManager.getApplication()
        val action = Runnable {
            FileDocumentManager.getInstance().reloadFiles(*files.toTypedArray())
        }

        if (app.isDispatchThread) {
            action.run()
        } else {
            app.invokeAndWait(action)
        }
    }

    private fun ack(port: Int, requestId: String, result: RefreshResultDto) {
        val params = JsonObject()
        params.addProperty("requestId", requestId)
        params.addProperty("ok", result.ok)
        params.addProperty("message", result.message)
        params.add("refreshedPaths", toJsonArray(result.refreshedPaths))
        params.add("skippedPaths", toJsonArray(result.skippedPaths))

        val body = JsonObject()
        body.addProperty("jsonrpc", "2.0")
        body.addProperty("id", 1)
        body.addProperty("method", "internal/refresh/ack")
        body.add("params", params)

        McpBackendClient.post(
            port,
            body.toString(),
            connectTimeoutMs = 300,
            readTimeoutMs = 1000
        )
    }

    private fun toJsonArray(values: List<String>): JsonArray {
        val array = JsonArray()
        values.forEach { array.add(it) }
        return array
    }

    private fun toPathOrNull(path: String?): Path? {
        if (path.isNullOrBlank()) return null
        return try {
            Path.of(path).toAbsolutePath().normalize()
        } catch (_: Exception) {
            null
        }
    }

    private fun isSameOrChild(path: Path, parent: Path): Boolean {
        return path == parent || path.startsWith(parent)
    }

    private data class RefreshRequestDto(
        val requestId: String,
        val solutionPath: String,
        val filePaths: List<String>
    )

    private data class RefreshResultDto(
        val ok: Boolean,
        val message: String,
        val refreshedPaths: List<String>,
        val skippedPaths: List<String>
    )
}
