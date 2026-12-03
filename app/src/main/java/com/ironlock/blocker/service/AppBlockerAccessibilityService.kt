package com.ironlock.blocker.service

import android.accessibilityservice.AccessibilityService
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.provider.Browser
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import com.ironlock.blocker.data.BlockStorage
import com.ironlock.blocker.ui.BlockedActivity

class AppBlockerAccessibilityService : AccessibilityService() {

    private lateinit var storage: BlockStorage
    private var lastWebsiteInterceptMs: Long = 0L
    private var lastAppBlockMs: Long = 0L
    private var lastAppBlockPkg: String? = null
    private var lastTamperBlockMs: Long = 0L

    companion object {
        private const val WEBSITE_DEBOUNCE_MS = 1800L
        private const val APP_BLOCK_DEBOUNCE_MS = 1000L
        private const val TAMPER_DEBOUNCE_MS = 1000L

        private val SETTINGS_PACKAGES = setOf(
            "com.android.settings",
            "com.google.android.packageinstaller",
            "com.android.packageinstaller"
        )

        private val TAMPER_KEYWORDS = listOf(
            "force stop", "uninstall", "deactivate", "use ironlock", "forget vpn", "disconnect"
        )

        /**
         * URL-bar view IDs per browser package. Looking up only the IDs that belong to the
         * foreground browser avoids up to 8 pointless tree searches per event.
         * (Previously Chrome Beta/Dev/Canary were listed as browsers but had no URL-bar ID,
         * so they were never checked.)
         */
        private val URL_BAR_IDS: Map<String, List<String>> = buildMap {
            listOf(
                "com.android.chrome", "com.chrome.beta", "com.chrome.dev", "com.chrome.canary",
                "com.brave.browser", "com.microsoft.emmx", "com.kiwibrowser.browser",
                "com.vivaldi.browser"
            ).forEach { put(it, listOf("$it:id/url_bar")) }
            put("org.mozilla.firefox", listOf("org.mozilla.firefox:id/mozac_browser_toolbar_url_view"))
            put("com.sec.android.app.sbrowser", listOf("com.sec.android.app.sbrowser:id/location_bar_edit_text"))
            put("com.opera.browser", listOf("com.opera.browser:id/url_field"))
            put("com.duckduckgo.mobile.android", listOf("com.duckduckgo.mobile.android:id/omnibarTextInput"))
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        storage = BlockStorage(this)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        if (event == null || !::storage.isInitialized) return
        val pkg = event.packageName?.toString() ?: return
        if (pkg == packageName) return

        // 1. Direct or Scheduled App Blocking (in-memory lookup, no IPC)
        val activeRule = storage.getActiveBlockRuleForPackage(pkg)
        if (activeRule != null) {
            val now = SystemClock.elapsedRealtime()
            // A blocked app emits a burst of events before HOME takes effect; launch the block screen once.
            if (pkg == lastAppBlockPkg && now - lastAppBlockMs < APP_BLOCK_DEBOUNCE_MS) return
            lastAppBlockPkg = pkg
            lastAppBlockMs = now

            val appLabel = runCatching {
                val ai = packageManager.getApplicationInfo(pkg, 0)
                packageManager.getApplicationLabel(ai).toString()
            }.getOrDefault(pkg)

            val scheduleNote = if (activeRule.isScheduled) {
                "Scheduled block (${activeRule.formatWindow()}). Automatically unlocks at ${activeRule.formatUnlockTime()}."
            } else {
                "This application is permanently locked in your IronLock vault."
            }
            triggerAppBlock(appLabel, scheduleNote)
            return
        }

        // Only Settings (when locked) and browsers need the window tree. Bail out early for every
        // other app so we never pay for the rootInActiveWindow IPC on ordinary scrolling/typing.
        val isGuardedSettings = pkg in SETTINGS_PACKAGES && storage.isVaultLocked()
        val urlBarIds = URL_BAR_IDS[pkg]
        if (!isGuardedSettings && urlBarIds == null) return

        // 2. Smart Anti-Tamper Settings Guard
        if (isGuardedSettings) {
            val now = SystemClock.elapsedRealtime()
            if (now - lastTamperBlockMs < TAMPER_DEBOUNCE_MS) return
            val root = rootInActiveWindow ?: return
            if (containsTamperKeywords(root)) {
                lastTamperBlockMs = now
                triggerAppBlock(
                    "IronLock Protection",
                    "Modifying or disabling IronLock in Settings is blocked while the vault is locked."
                )
            }
            return
        }

        // 3. Smooth Browser URL Guard (does NOT close the browser)
        if (urlBarIds != null) {
            if (storage.getBlockedDomains().isEmpty()) return
            val now = SystemClock.elapsedRealtime()
            if (now - lastWebsiteInterceptMs < WEBSITE_DEBOUNCE_MS) return
            val root = rootInActiveWindow ?: return

            for (viewId in urlBarIds) {
                val nodes = root.findAccessibilityNodeInfosByViewId(viewId)
                try {
                    for (node in nodes) {
                        if (node.isFocused) continue // user is still typing

                        val urlText = node.text?.toString()?.trim() ?: continue
                        val matchedDomain = storage.matchBlockedDomain(urlText) ?: continue

                        lastWebsiteInterceptMs = now
                        if (node.isEditable) {
                            val args = Bundle().apply {
                                putCharSequence(
                                    AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,
                                    "about:blank"
                                )
                            }
                            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
                        }
                        triggerWebsiteBlockInBrowser(pkg, matchedDomain)
                        return
                    }
                } finally {
                    nodes.forEach { recycleCompat(it) }
                }
            }
        }
    }

    /**
     * Uses the system-side text search instead of copying the entire window's text into a
     * String on every content change. Short-circuits as soon as "IronLock" is absent,
     * which is the common case for normal Settings pages.
     */
    private fun containsTamperKeywords(root: AccessibilityNodeInfo): Boolean {
        val ironLockNodes = root.findAccessibilityNodeInfosByText("IronLock")
        val mentionsIronLock = ironLockNodes.isNotEmpty()
        ironLockNodes.forEach { recycleCompat(it) }
        if (!mentionsIronLock) return false

        for (keyword in TAMPER_KEYWORDS) {
            val hits = root.findAccessibilityNodeInfosByText(keyword)
            val found = hits.isNotEmpty()
            hits.forEach { recycleCompat(it) }
            if (found) return true
        }
        return false
    }

    @Suppress("DEPRECATION")
    private fun recycleCompat(node: AccessibilityNodeInfo) {
        // recycle() is a no-op from API 33; below that it returns the node to the pool.
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) runCatching { node.recycle() }
    }

    private fun triggerWebsiteBlockInBrowser(browserPkg: String, blockedDomain: String) {
        runCatching {
            val blankIntent = Intent(Intent.ACTION_VIEW, Uri.parse("about:blank")).apply {
                setPackage(browserPkg)
                putExtra(Browser.EXTRA_APPLICATION_ID, browserPkg)
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(blankIntent)
        }

        val blockScreen = Intent(this, BlockedActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            putExtra(BlockedActivity.EXTRA_IS_WEBSITE, true)
            putExtra(BlockedActivity.EXTRA_TARGET, blockedDomain)
        }
        startActivity(blockScreen)
    }

    private fun triggerAppBlock(targetApp: String, detailNote: String) {
        performGlobalAction(GLOBAL_ACTION_HOME)
        val blockScreen = Intent(this, BlockedActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            putExtra(BlockedActivity.EXTRA_IS_WEBSITE, false)
            putExtra(BlockedActivity.EXTRA_TARGET, targetApp)
            putExtra(BlockedActivity.EXTRA_NOTE, detailNote)
        }
        startActivity(blockScreen)
    }

    override fun onInterrupt() {}
}
