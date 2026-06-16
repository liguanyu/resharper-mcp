package com.jlight.resharpermcp

import com.google.gson.Gson
import com.google.gson.JsonArray
import com.google.gson.JsonObject
import com.google.gson.JsonParser
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.HttpURLConnection
import java.net.URI
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.nio.file.Path
import kotlin.io.path.createDirectories
import kotlin.io.path.exists

data class McpSettings(
    var host: String = McpSettingsStore.DEFAULT_HOST,
    var port: Int = McpSettingsStore.DEFAULT_PORT,
    var serverEnabled: Boolean = true,
    var disabledTools: MutableList<String> = mutableListOf()
) {
    fun normalized(): McpSettings {
        val normalizedHost = host.trim().ifBlank { McpSettingsStore.DEFAULT_HOST }
        val normalizedPort = if (port in 1..65535) port else McpSettingsStore.DEFAULT_PORT
        val tools = disabledTools
            .map { it.trim() }
            .filter { it.isNotEmpty() }
            .distinctBy { it.lowercase() }
            .sorted()
            .toMutableList()
        return copy(host = normalizedHost, port = normalizedPort, disabledTools = tools)
    }
}

data class McpToolInfo(val name: String, val description: String)

object McpSettingsStore {
    const val DEFAULT_HOST = "127.0.0.1"
    const val DEFAULT_PORT = 23741
    private val gson = Gson()

    val path: Path
        get() {
            val appData = System.getenv("APPDATA")
                ?: System.getProperty("user.home")
            return Path.of(appData, "ReSharperMcp", "settings.json")
        }

    fun load(): McpSettings {
        if (!path.exists()) {
            val envPort = System.getenv("RESHARPER_MCP_PORT")?.toIntOrNull()
            return McpSettings(port = envPort ?: DEFAULT_PORT).normalized()
        }

        return try {
            Files.newBufferedReader(path, StandardCharsets.UTF_8).use { reader ->
                val root = JsonParser.parseReader(reader).asJsonObject
                fromJson(root)
            }.normalized()
        } catch (_: Exception) {
            McpSettings()
        }
    }

    fun save(settings: McpSettings) {
        val normalized = settings.normalized()
        path.parent.createDirectories()
        Files.newBufferedWriter(path, StandardCharsets.UTF_8).use { writer ->
            gson.toJson(toJson(normalized), writer)
        }
    }

    fun fromJson(root: JsonObject): McpSettings {
        val disabledTools = mutableListOf<String>()
        root.getAsJsonArray("disabledTools")?.forEach { item ->
            item.asString?.let { disabledTools.add(it) }
        }

        return McpSettings(
            host = root.get("host")?.asString ?: DEFAULT_HOST,
            port = root.get("port")?.asInt ?: DEFAULT_PORT,
            serverEnabled = root.get("serverEnabled")?.asBoolean ?: true,
            disabledTools = disabledTools
        ).normalized()
    }

    fun toJson(settings: McpSettings): JsonObject {
        val normalized = settings.normalized()
        val root = JsonObject()
        root.addProperty("host", normalized.host)
        root.addProperty("port", normalized.port)
        root.addProperty("serverEnabled", normalized.serverEnabled)
        val tools = JsonArray()
        normalized.disabledTools.forEach { tools.add(it) }
        root.add("disabledTools", tools)
        return root
    }
}

object McpToolCatalog {
    val tools = listOf(
        McpToolInfo("apply_quick_fix", "Apply a ReSharper quick-fix at a position"),
        McpToolInfo("browse_namespace", "Browse namespace hierarchy"),
        McpToolInfo("complete_at", "Get code completion suggestions at a caret position"),
        McpToolInfo("find_implementations", "Find implementations of interfaces, abstract classes, and overrides"),
        McpToolInfo("find_usages", "Find all references to a symbol"),
        McpToolInfo("fix_usings", "Fix missing using directives in C# files"),
        McpToolInfo("flow", "Describe control flow of a method or type"),
        McpToolInfo("format_file", "Format, clean up, or apply code style to a file"),
        McpToolInfo("generate_members", "Generate members on a type"),
        McpToolInfo("get_call_hierarchy", "Build an incoming or outgoing call hierarchy tree"),
        McpToolInfo("get_diagnostics", "Run daemon inspections on a file"),
        McpToolInfo("get_file_errors", "Get compile errors and unresolved references"),
        McpToolInfo("get_solution_structure", "List projects, target frameworks, and project references"),
        McpToolInfo("get_symbol_info", "Get detailed symbol info"),
        McpToolInfo("get_symbol_source", "Get the full declaration source code of a symbol"),
        McpToolInfo("get_type_hierarchy", "Get the inheritance hierarchy of a type"),
        McpToolInfo("go_to_definition", "Navigate to a symbol's declaration"),
        McpToolInfo("list_quick_fixes", "List ReSharper quick-fixes available at a position"),
        McpToolInfo("list_symbols_in_file", "List all declarations in a file"),
        McpToolInfo("refresh_files", "Refresh existing solution files from disk before PSI-backed tools"),
        McpToolInfo("rename_symbol", "Semantic solution-wide rename of a symbol"),
        McpToolInfo("search_symbol", "Search symbols by name across the solution")
    )
}

data class McpBackendConfig(
    val settings: McpSettings,
    val tools: List<McpToolInfo>
)

data class McpApplyResult(val ok: Boolean, val message: String?)

object McpBackendClient {
    fun fetchConfig(settings: McpSettings = McpSettingsStore.load()): McpBackendConfig? {
        val response = post(settings.port, """{"jsonrpc":"2.0","id":1,"method":"internal/config","params":{}}""")
            ?: return null
        val result = JsonParser.parseString(response).asJsonObject.getAsJsonObject("result") ?: return null
        val tools = result.getAsJsonArray("tools")?.mapNotNull { item ->
            val obj = item.asJsonObject
            val name = obj.get("name")?.asString ?: return@mapNotNull null
            val description = obj.get("description")?.asString ?: ""
            McpToolInfo(name, description)
        } ?: emptyList()
        return McpBackendConfig(McpSettingsStore.fromJson(result), tools)
    }

    fun applyConfig(settings: McpSettings, previousPort: Int): McpApplyResult? {
        val body = JsonObject()
        body.addProperty("jsonrpc", "2.0")
        body.addProperty("id", 1)
        body.addProperty("method", "internal/apply_config")
        body.add("params", McpSettingsStore.toJson(settings))

        val response = post(previousPort, Gson().toJson(body)) ?: return null
        return try {
            val result = JsonParser.parseString(response).asJsonObject.getAsJsonObject("result")
            McpApplyResult(
                ok = result?.get("ok")?.asBoolean ?: false,
                message = result?.get("message")?.asString
            )
        } catch (_: Exception) {
            null
        }
    }

    fun post(
        port: Int,
        body: String,
        connectTimeoutMs: Int = 2000,
        readTimeoutMs: Int = 5000
    ): String? {
        val url = URI("http://127.0.0.1:$port/").toURL()
        val conn = url.openConnection() as HttpURLConnection
        try {
            conn.requestMethod = "POST"
            conn.setRequestProperty("Content-Type", "application/json")
            conn.doOutput = true
            conn.connectTimeout = connectTimeoutMs
            conn.readTimeout = readTimeoutMs
            conn.outputStream.use { it.write(body.toByteArray(Charsets.UTF_8)) }
            if (conn.responseCode != 200) return null
            return BufferedReader(InputStreamReader(conn.inputStream, Charsets.UTF_8)).use { it.readText() }
        } finally {
            conn.disconnect()
        }
    }
}
