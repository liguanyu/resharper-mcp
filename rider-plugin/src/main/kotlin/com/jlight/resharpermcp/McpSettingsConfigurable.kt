package com.jlight.resharpermcp

import com.intellij.openapi.options.Configurable
import com.intellij.openapi.options.ConfigurationException
import com.intellij.ui.components.JBCheckBox
import com.intellij.ui.components.JBLabel
import com.intellij.ui.components.JBScrollPane
import com.intellij.ui.components.JBTextField
import java.awt.BorderLayout
import java.awt.GridBagConstraints
import java.awt.GridBagLayout
import javax.swing.JComponent
import javax.swing.JPanel

class McpSettingsConfigurable : Configurable {
    private var rootPanel: JPanel? = null
    private lateinit var enabledCheckBox: JBCheckBox
    private lateinit var hostField: JBTextField
    private lateinit var portField: JBTextField
    private lateinit var toolsPanel: JPanel
    private var loadedSettings: McpSettings = McpSettingsStore.load()
    private var tools: List<McpToolInfo> = McpToolCatalog.tools
    private val toolChecks = linkedMapOf<String, JBCheckBox>()

    override fun getDisplayName(): String = "MCP Server"

    override fun createComponent(): JComponent {
        if (rootPanel == null) {
            enabledCheckBox = JBCheckBox("Enable MCP server")
            hostField = JBTextField()
            portField = JBTextField()
            toolsPanel = JPanel(GridBagLayout())

            val form = JPanel(GridBagLayout())
            val c = GridBagConstraints()
            c.fill = GridBagConstraints.HORIZONTAL
            c.weightx = 1.0
            c.gridx = 0
            c.gridy = 0
            c.gridwidth = 2
            form.add(enabledCheckBox, c)

            c.gridwidth = 1
            c.gridy++
            c.gridx = 0
            c.weightx = 0.0
            form.add(JBLabel("Host:"), c)
            c.gridx = 1
            c.weightx = 1.0
            form.add(hostField, c)

            c.gridy++
            c.gridx = 0
            c.weightx = 0.0
            form.add(JBLabel("Port:"), c)
            c.gridx = 1
            c.weightx = 1.0
            form.add(portField, c)

            c.gridy++
            c.gridx = 0
            c.gridwidth = 2
            c.weightx = 1.0
            form.add(JBLabel("Exposed tools:"), c)

            val panel = JPanel(BorderLayout())
            panel.add(form, BorderLayout.NORTH)
            panel.add(JBScrollPane(toolsPanel), BorderLayout.CENTER)
            rootPanel = panel
            reset()
        }

        return rootPanel!!
    }

    override fun isModified(): Boolean {
        if (rootPanel == null) return false
        return readUi().normalized() != loadedSettings.normalized()
    }

    override fun apply() {
        val previousPort = loadedSettings.port
        val raw = readUi()
        if (raw.port !in 1..65535)
            throw ConfigurationException("Port must be between 1 and 65535.")
        if (raw.host.isBlank())
            throw ConfigurationException("Host must not be empty.")

        val next = raw.normalized()
        val applyResult = McpBackendClient.applyConfig(next, previousPort)
        if (applyResult != null && !applyResult.ok) {
            throw ConfigurationException(applyResult.message ?: "Failed to apply MCP server settings.")
        }

        McpSettingsStore.save(next)
        loadedSettings = next.normalized()
    }

    override fun reset() {
        val backendConfig = McpBackendClient.fetchConfig()
        loadedSettings = backendConfig?.settings ?: McpSettingsStore.load()
        tools = (backendConfig?.tools ?: emptyList()).ifEmpty { McpToolCatalog.tools }
        renderTools()

        val normalized = loadedSettings.normalized()
        enabledCheckBox.isSelected = normalized.serverEnabled
        hostField.text = normalized.host
        portField.text = normalized.port.toString()

        val disabled = normalized.disabledTools.toSet()
        toolChecks.forEach { (name, checkBox) ->
            checkBox.isSelected = !disabled.contains(name)
        }
    }

    override fun disposeUIResources() {
        rootPanel = null
        toolChecks.clear()
    }

    private fun renderTools() {
        toolsPanel.removeAll()
        toolChecks.clear()

        val c = GridBagConstraints()
        c.fill = GridBagConstraints.HORIZONTAL
        c.weightx = 1.0
        c.gridx = 0
        c.gridy = 0

        tools.sortedBy { it.name }.forEach { tool ->
            val row = JPanel(BorderLayout(12, 0))
            val checkBox = JBCheckBox(tool.name)
            toolChecks[tool.name] = checkBox
            row.add(checkBox, BorderLayout.WEST)
            row.add(JBLabel(tool.description), BorderLayout.CENTER)
            toolsPanel.add(row, c)
            c.gridy++
        }

        c.weighty = 1.0
        toolsPanel.add(JPanel(), c)
        toolsPanel.revalidate()
        toolsPanel.repaint()
    }

    private fun readUi(): McpSettings {
        val disabledTools = toolChecks
            .filterValues { !it.isSelected }
            .keys
            .toMutableList()

        return McpSettings(
            host = hostField.text,
            port = portField.text.trim().toIntOrNull() ?: -1,
            serverEnabled = enabledCheckBox.isSelected,
            disabledTools = disabledTools
        )
    }
}
