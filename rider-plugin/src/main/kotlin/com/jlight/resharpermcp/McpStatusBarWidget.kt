package com.jlight.resharpermcp

import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.ui.popup.JBPopupFactory
import com.intellij.openapi.ui.popup.PopupStep
import com.intellij.openapi.ui.popup.util.BaseListPopupStep
import com.intellij.openapi.wm.StatusBar
import com.intellij.openapi.wm.StatusBarWidget
import com.intellij.util.concurrency.AppExecutorUtil
import org.jetbrains.annotations.Nls
import java.awt.Component
import java.awt.event.MouseEvent
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import com.intellij.util.Consumer

class McpStatusBarWidget : StatusBarWidget, StatusBarWidget.TextPresentation {
    companion object {
        const val ID = "ReSharperMcp_fork.StatusBar"
        private const val POLL_INTERVAL_SECONDS = 5L
    }

    private var statusBar: StatusBar? = null
    private var pollFuture: ScheduledFuture<*>? = null

    // Cached status — written from pooled thread, read from EDT
    @Volatile private var connected: Boolean = false
    @Volatile private var host: String = McpSettingsStore.DEFAULT_HOST
    @Volatile private var port: Int = McpSettingsStore.DEFAULT_PORT
    @Volatile private var serverEnabled: Boolean = true
    @Volatile private var role: String = "unknown"
    @Volatile private var solutions: List<SolutionInfo> = emptyList()

    override fun ID(): String = ID

    override fun install(statusBar: StatusBar) {
        this.statusBar = statusBar
        pollFuture = AppExecutorUtil.getAppScheduledExecutorService()
            .scheduleWithFixedDelay(::poll, 0, POLL_INTERVAL_SECONDS, TimeUnit.SECONDS)
    }

    override fun getPresentation(): StatusBarWidget.WidgetPresentation = this

    // --- TextPresentation ---

    @Nls
    override fun getText(): String {
        if (!connected) return "MCP: offline"
        return if (serverEnabled) "MCP: $port" else "MCP: disabled"
    }

    override fun getAlignment(): Float = Component.CENTER_ALIGNMENT

    override fun getTooltipText(): String = "ReSharper MCP Server"

    override fun getClickConsumer(): Consumer<MouseEvent>? = Consumer { event ->
        showPopup(event.component)
    }

    // --- Popup ---

    private fun showPopup(component: Component) {
        val items = mutableListOf<PopupItem>()

        if (connected) {
            items.add(PopupItem("Status: Running (${role.replaceFirstChar { it.uppercase() }})", false))
            items.add(PopupItem("Enabled: ${if (serverEnabled) "Yes" else "No"}", false))
            items.add(PopupItem("Endpoint: http://$host:$port/", false))
            if (solutions.isNotEmpty()) {
                items.add(PopupItem("───", false))
                items.add(PopupItem("Solutions:", false))
                solutions.forEach { items.add(PopupItem("  ${it.name}", false)) }
            }
            items.add(PopupItem("───", false))
            items.add(PopupItem("Restart Server", true))
        } else {
            items.add(PopupItem("Status: Offline", false))
            items.add(PopupItem("Endpoint: http://$host:$port/", false))
        }

        val popup = JBPopupFactory.getInstance().createListPopup(
            object : BaseListPopupStep<PopupItem>("MCP Server", items) {
                override fun getTextFor(value: PopupItem): String = value.text

                override fun isSelectable(value: PopupItem): Boolean = value.actionable

                override fun onChosen(selectedValue: PopupItem, finalChoice: Boolean): PopupStep<*>? {
                    if (selectedValue.text == "Restart Server") {
                        doRestart()
                    }
                    return FINAL_CHOICE
                }
            }
        )

        popup.showUnderneathOf(component)
    }

    // --- Polling ---

    private fun poll() {
        val settings = McpSettingsStore.load()
        host = settings.host
        port = settings.port
        serverEnabled = settings.serverEnabled

        try {
            val response = McpBackendClient.post(
                port,
                """{"jsonrpc":"2.0","id":1,"method":"internal/status","params":{}}"""
            )
            if (response != null) {
                parseStatus(response)
                connected = true
            } else {
                connected = false
                solutions = emptyList()
            }
        } catch (_: Exception) {
            connected = false
            solutions = emptyList()
        }

        // Update widget text on EDT
        ApplicationManager.getApplication().invokeLater {
            statusBar?.updateWidget(ID)
        }
    }

    private fun parseStatus(json: String) {
        try {
            val resultStart = json.indexOf("\"result\"")
            if (resultStart < 0) return

            // Extract role
            val roleMatch = Regex("\"role\"\\s*:\\s*\"(\\w+)\"").find(json)
            if (roleMatch != null) {
                role = roleMatch.groupValues[1]
            }

            val enabledMatch = Regex("\"serverEnabled\"\\s*:\\s*(true|false)").find(json)
            if (enabledMatch != null) {
                serverEnabled = enabledMatch.groupValues[1].toBoolean()
            }

            val hostMatch = Regex("\"host\"\\s*:\\s*\"([^\"]+)\"").find(json)
            if (hostMatch != null) {
                host = hostMatch.groupValues[1]
            }

            // Extract solution names from the "solutions" array
            val solutionsList = mutableListOf<SolutionInfo>()
            val namePattern = Regex("\"name\"\\s*:\\s*\"([^\"]+)\"")
            val solutionsStart = json.indexOf("\"solutions\"")
            if (solutionsStart >= 0) {
                val solutionsJson = json.substring(solutionsStart)
                namePattern.findAll(solutionsJson).forEach { match ->
                    solutionsList.add(SolutionInfo(match.groupValues[1]))
                }
            }
            solutions = solutionsList
        } catch (_: Exception) {
            // Parse error — keep previous state
        }
    }

    // --- Restart ---

    private fun doRestart() {
        AppExecutorUtil.getAppExecutorService().submit {
            try {
                McpBackendClient.post(port, """{"jsonrpc":"2.0","id":1,"method":"internal/restart","params":{}}""")
                connected = false
                ApplicationManager.getApplication().invokeLater {
                    statusBar?.updateWidget(ID)
                }
            } catch (_: Exception) {
                // Will show offline on next poll
            }
        }
    }

    // --- Lifecycle ---

    override fun dispose() {
        pollFuture?.cancel(false)
    }

    private data class SolutionInfo(val name: String)
    private data class PopupItem(val text: String, val actionable: Boolean)
}
