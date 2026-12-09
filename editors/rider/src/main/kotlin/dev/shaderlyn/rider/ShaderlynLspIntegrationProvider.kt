package dev.shaderlyn.rider

import com.google.gson.JsonObject
import com.intellij.execution.configurations.GeneralCommandLine
import com.intellij.ide.plugins.cl.PluginAwareClassLoader
import com.intellij.notification.NotificationGroupManager
import com.intellij.notification.NotificationType
import com.intellij.openapi.project.Project
import com.intellij.openapi.util.SystemInfo
import com.intellij.openapi.vfs.VirtualFile
import com.intellij.platform.lsp.api.LspIntegrationProvider
import com.intellij.platform.lsp.api.ProjectWideLspClientDescriptor
import com.intellij.platform.lsp.api.customization.LspCompletionCustomizer
import com.intellij.platform.lsp.api.customization.LspCompletionDisabled
import com.intellij.platform.lsp.api.customization.LspCustomization
import com.intellij.platform.lsp.api.customization.LspFindReferencesCustomizer
import com.intellij.platform.lsp.api.customization.LspFindReferencesDisabled
import com.intellij.platform.lsp.api.customization.LspGoToDefinitionCustomizer
import com.intellij.platform.lsp.api.customization.LspGoToDefinitionDisabled
import com.intellij.platform.lsp.api.customization.LspHoverCustomizer
import com.intellij.platform.lsp.api.customization.LspHoverDisabled
import java.nio.file.Files

/** 対応する拡張子は VS Code の documentSelector と言語サーバーの定義に合わせる。 */
internal class ShaderlynLspIntegrationProvider : LspIntegrationProvider {
    override fun fileOpened(project: Project, file: VirtualFile, clientStarter: LspIntegrationProvider.LspClientStarter) {
        if (isShaderFile(file)) {
            clientStarter.ensureClientStarted(ShaderlynLspClientDescriptor(project))
        }
    }
}

private val shaderExtensions = setOf(
    "shader", "hlsl", "hlsli", "cginc", "hlslinc", "compute", "usf", "ush",
    "vert", "frag", "comp", "geom", "tesc", "tese", "task", "rgen", "rint", "rahit", "rchit", "rmiss", "rcall", "glsl",
    "gdshader", "gdshaderinc", "slang", "wgsl",
)

internal fun isShaderFile(file: VirtualFile): Boolean = isShaderFileName(file.name)

internal fun isShaderFileName(name: String): Boolean = name.substringAfterLast('.', "").lowercase() in shaderExtensions

/** Rider の補完・ホバー・移動と重複しないよう、languageFeatures を無効にして診断とコードアクションだけを受け取る。 */
private class ShaderlynLspClientDescriptor(project: Project) : ProjectWideLspClientDescriptor(project, "Shaderlyn") {
    override fun isSupportedFile(file: VirtualFile): Boolean = isShaderFile(file)

    override fun createCommandLine(): GeneralCommandLine = GeneralCommandLine(serverPath().toString())

    override fun createInitializationOptions(): Any = JsonObject().apply { addProperty("languageFeatures", false) }

    override val lspCustomization: LspCustomization = object : LspCustomization() {
        override val hoverCustomizer: LspHoverCustomizer = LspHoverDisabled
        override val completionCustomizer: LspCompletionCustomizer = LspCompletionDisabled
        override val goToDefinitionCustomizer: LspGoToDefinitionCustomizer = LspGoToDefinitionDisabled
        override val findReferencesCustomizer: LspFindReferencesCustomizer = LspFindReferencesDisabled
    }

    // 実行ファイルはユーザー設定だけで指定できる。指定先が存在しない場合は通知し、同梱版で診断を続ける。
    private fun serverPath(): java.nio.file.Path {
        ShaderlynSettings.getInstance().state.serverPath?.takeIf { it.isNotBlank() }?.let { configured ->
            val path = java.nio.file.Path.of(configured.trim().trim('"'))
            if (Files.isRegularFile(path)) {
                return path
            }

            NotificationGroupManager.getInstance().getNotificationGroup(NOTIFICATION_GROUP)
                .createNotification(
                    "Shaderlyn",
                    "設定の言語サーバーが見つからないため、プラグインに同梱したものを使います: $path<br>" +
                        "Settings > Tools > Shaderlyn の「実行ファイル」を確認してください。",
                    NotificationType.WARNING,
                )
                .notify(project)
        }

        // PluginManagerCore.getPlugin などは内部 API (Plugin Verifier が報告する) なので、このクラスを読み込んだクラスローダーから求める。
        val plugin = (javaClass.classLoader as? PluginAwareClassLoader)?.pluginDescriptor
            ?: error("プラグイン $PLUGIN_ID が見つかりません。")
        val executable = if (SystemInfo.isWindows) "shaderlyn-lsp.exe" else "shaderlyn-lsp"
        val path = plugin.pluginPath.resolve("server").resolve(executable)
        check(Files.isRegularFile(path)) { "言語サーバーが見つかりません: $path" }

        // プラグインの zip を展開するときに、実行の権限が落ちることがある (Linux・macOS)。
        if (!SystemInfo.isWindows && !Files.isExecutable(path)) {
            check(path.toFile().setExecutable(true)) {
                "言語サーバーに実行の権限を付けられません。プラグインのフォルダーに書き込めるかを確認してください: $path"
            }
        }

        return path
    }
}

internal const val PLUGIN_ID = "dev.shaderlyn"

/** 通知のグループ (plugin.xml の notificationGroup)。 */
internal const val NOTIFICATION_GROUP = "Shaderlyn"
