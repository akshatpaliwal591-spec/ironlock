package com.ironlock.blocker.data

import android.content.Context
import android.content.SharedPreferences
import android.util.Base64
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Calendar
import java.util.Locale
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

enum class LockMode {
    NONE,
    FOREVER,
    RANDOM_PASSWORD
}

data class AppBlockRule(
    val packageName: String,
    val startMinutes: Int = -1, // -1 = Always blocked (24/7)
    val endMinutes: Int = -1
) {
    val isScheduled: Boolean
        get() = startMinutes in 0..1439 && endMinutes in 0..1439 && startMinutes != endMinutes

    fun isActiveNow(cal: Calendar = Calendar.getInstance()): Boolean {
        if (!isScheduled) return true
        val now = cal.get(Calendar.HOUR_OF_DAY) * 60 + cal.get(Calendar.MINUTE)
        return if (startMinutes < endMinutes) {
            // Same-day window, e.g., 06:00 to 09:00
            now in startMinutes until endMinutes
        } else {
            // Overnight window, e.g., 22:00 to 06:00
            now >= startMinutes || now < endMinutes
        }
    }

    fun formatWindow(): String {
        if (!isScheduled) return "Always (24/7)"
        return "${formatMinutes(startMinutes)} – ${formatMinutes(endMinutes)}"
    }

    fun formatUnlockTime(): String = formatMinutes(endMinutes)

    companion object {
        fun formatMinutes(totalMinutes: Int): String {
            val h24 = (totalMinutes / 60) % 24
            val m = totalMinutes % 60
            val amPm = if (h24 < 12) "AM" else "PM"
            val h12 = when {
                h24 == 0 -> 12
                h24 > 12 -> h24 - 12
                else -> h24
            }
            return String.format(Locale.US, "%d:%02d %s", h12, m, amPm)
        }
    }
}

/**
 * Persistent storage for IronLock rules and lock state.
 *
 * Reads are served from a process-wide in-memory cache, so the hot paths
 * (every DNS query in the VPN, every window change in the accessibility
 * service) no longer copy and re-parse SharedPreferences on each call.
 * The cache is dropped whenever this class writes, and also whenever the
 * underlying prefs change through any other path.
 *
 * The public API is unchanged from v3.0.
 */
class BlockStorage(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    init {
        ensureListener(prefs)
    }

    companion object {
        private const val PREFS_NAME = "ironlock_vault"
        private const val KEY_DOMAINS = "blocked_domains"
        private const val KEY_PACKAGES = "blocked_packages"
        private const val KEY_APP_SCHEDULES = "app_schedules_v3" // format: "pkg|startMin|endMin"
        private const val KEY_LOCK_MODE = "lock_mode"
        private const val KEY_PWD_HASH = "pwd_hash"
        private const val KEY_PWD_SALT = "pwd_salt"
        private const val KEY_VPN_SHOULD_RUN = "vpn_should_run"
        private const val ALPHANUMERIC =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"

        // ---- Process-wide cache (immutable snapshots behind volatile refs) ----
        @Volatile private var cachedDomains: Set<String>? = null
        @Volatile private var cachedRules: Map<String, AppBlockRule>? = null
        @Volatile private var cachedSortedRules: List<AppBlockRule>? = null
        @Volatile private var cachedLockMode: LockMode? = null

        // SharedPreferences keeps listeners in a WeakHashMap, so we must hold a strong ref.
        private val prefsListener =
            SharedPreferences.OnSharedPreferenceChangeListener { _, key -> invalidate(key) }
        @Volatile private var listenerRegistered = false

        private fun ensureListener(prefs: SharedPreferences) {
            if (listenerRegistered) return
            synchronized(this) {
                if (!listenerRegistered) {
                    prefs.registerOnSharedPreferenceChangeListener(prefsListener)
                    listenerRegistered = true
                }
            }
        }

        private fun invalidate(key: String?) {
            when (key) {
                KEY_DOMAINS -> cachedDomains = null
                KEY_PACKAGES, KEY_APP_SCHEDULES -> {
                    cachedRules = null
                    cachedSortedRules = null
                }
                KEY_LOCK_MODE -> cachedLockMode = null
                null -> { // prefs.clear() on API 30+
                    cachedDomains = null
                    cachedRules = null
                    cachedSortedRules = null
                    cachedLockMode = null
                }
            }
        }
    }

    // ------------------------------------------------------------------ reads

    fun getBlockedDomains(): Set<String> {
        cachedDomains?.let { return it }
        val fresh = HashSet(prefs.getStringSet(KEY_DOMAINS, emptySet()) ?: emptySet<String>())
        cachedDomains = fresh
        return fresh
    }

    private fun getRuleMap(): Map<String, AppBlockRule> {
        cachedRules?.let { return it }
        val map = HashMap<String, AppBlockRule>()
        // Backward compatibility with v1/v2 blocked packages (24/7)
        val legacyPkgs = prefs.getStringSet(KEY_PACKAGES, emptySet()) ?: emptySet()
        for (pkg in legacyPkgs) {
            if (pkg.isNotBlank()) map[pkg] = AppBlockRule(pkg, -1, -1)
        }
        // Scheduled or updated v3 rules override legacy entries
        val rawSchedules = prefs.getStringSet(KEY_APP_SCHEDULES, emptySet()) ?: emptySet()
        for (entry in rawSchedules) {
            val parts = entry.split("|")
            if (parts.size == 3) {
                val pkg = parts[0]
                val start = parts[1].toIntOrNull() ?: -1
                val end = parts[2].toIntOrNull() ?: -1
                if (pkg.isNotBlank()) map[pkg] = AppBlockRule(pkg, start, end)
            }
        }
        cachedRules = map
        return map
    }

    fun getAppRules(): List<AppBlockRule> {
        cachedSortedRules?.let { return it }
        val sorted = getRuleMap().values.sortedBy { it.packageName }
        cachedSortedRules = sorted
        return sorted
    }

    /** O(1) lookup instead of re-parsing and scanning every rule. */
    fun getAppRule(packageName: String): AppBlockRule? = getRuleMap()[packageName]

    fun getActiveBlockRuleForPackage(packageName: String): AppBlockRule? {
        val rule = getAppRule(packageName) ?: return null
        return if (rule.isActiveNow()) rule else null
    }

    fun getLockMode(): LockMode {
        cachedLockMode?.let { return it }
        val raw = prefs.getString(KEY_LOCK_MODE, LockMode.NONE.name) ?: LockMode.NONE.name
        val mode = runCatching { LockMode.valueOf(raw) }.getOrDefault(LockMode.NONE)
        cachedLockMode = mode
        return mode
    }

    fun isVaultLocked(): Boolean = getLockMode() != LockMode.NONE

    fun setVpnShouldRun(shouldRun: Boolean) {
        prefs.edit().putBoolean(KEY_VPN_SHOULD_RUN, shouldRun).apply()
    }

    fun shouldVpnRun(): Boolean = prefs.getBoolean(KEY_VPN_SHOULD_RUN, false)

    // ---------------------------------------------------------------- domains

    fun normalizeDomain(input: String): String {
        var d = input.trim().lowercase(Locale.ROOT)
        d = d.removePrefix("https://").removePrefix("http://")
        d = d.substringBefore("/").substringBefore("?").substringBefore("#")
        d = d.substringAfterLast("@")          // strip "user:pass@" userinfo
        d = d.substringBefore(":")             // strip port
        d = d.trimEnd('.')                     // FQDN form from DNS: "example.com."
        d = d.removePrefix("www.").removePrefix("m.")
        return d
    }

    fun addBlockedDomain(rawDomain: String): Boolean {
        val domain = normalizeDomain(rawDomain)
        if (domain.isBlank() || !domain.contains(".") || domain.contains(" ")) return false
        val current = getBlockedDomains()
        if (domain in current) return true
        val updated = HashSet(current).apply { add(domain) }
        prefs.edit().putStringSet(KEY_DOMAINS, updated).apply()
        cachedDomains = updated
        return true
    }

    fun removeBlockedDomain(domain: String): Boolean {
        if (isVaultLocked()) return false
        val current = getBlockedDomains()
        if (domain !in current) return false
        val updated = HashSet(current).apply { remove(domain) }
        prefs.edit().putStringSet(KEY_DOMAINS, updated).apply()
        cachedDomains = updated
        return true
    }

    /**
     * Returns the blocked entry that covers [urlOrHost], or null.
     *
     * Walks the host's parent domains (a.b.example.com -> b.example.com -> example.com -> com)
     * and does a hash lookup at each step: O(number of labels) per query instead of
     * O(number of blocked domains), which matters because the VPN calls this for every DNS packet.
     */
    fun matchBlockedDomain(urlOrHost: String): String? {
        val trimmed = urlOrHost.trim()
        if (trimmed.isEmpty() || trimmed.contains(' ')) return null
        val host = normalizeDomain(trimmed)
        if (host.isEmpty() || !host.contains('.')) return null

        val domains = getBlockedDomains()
        if (domains.isEmpty()) return null

        var candidate = host
        while (true) {
            if (candidate in domains) return candidate
            val dot = candidate.indexOf('.')
            if (dot < 0 || dot == candidate.length - 1) return null
            candidate = candidate.substring(dot + 1)
        }
    }

    fun isDomainBlocked(host: String): Boolean = matchBlockedDomain(host) != null

    // ------------------------------------------------------------------- apps

    fun addOrUpdateAppRule(packageName: String, startMinutes: Int = -1, endMinutes: Int = -1): Boolean {
        if (packageName.isBlank()) return false

        // While locked, an existing rule may only be made stricter (switched to 24/7), never weakened.
        if (isVaultLocked()) {
            val existing = getAppRule(packageName)
            val newRule = AppBlockRule(packageName, startMinutes, endMinutes)
            if (existing != null && (newRule.isScheduled || !existing.isScheduled)) return false
        }

        val legacy = (prefs.getStringSet(KEY_PACKAGES, emptySet()) ?: emptySet()).toMutableSet()
        legacy.remove(packageName)

        val prefix = "$packageName|"
        val current = (prefs.getStringSet(KEY_APP_SCHEDULES, emptySet()) ?: emptySet())
            .filterNotTo(HashSet<String>()) { it.startsWith(prefix) }
        current.add("$packageName|$startMinutes|$endMinutes")

        prefs.edit()
            .putStringSet(KEY_PACKAGES, legacy)
            .putStringSet(KEY_APP_SCHEDULES, current)
            .apply()
        invalidate(KEY_APP_SCHEDULES)
        return true
    }

    fun removeAppRule(packageName: String): Boolean {
        if (isVaultLocked()) return false
        val legacy = (prefs.getStringSet(KEY_PACKAGES, emptySet()) ?: emptySet()).toMutableSet()
        val removedLegacy = legacy.remove(packageName)

        val prefix = "$packageName|"
        val current = (prefs.getStringSet(KEY_APP_SCHEDULES, emptySet()) ?: emptySet()).toMutableSet()
        val removedSched = current.removeAll { it.startsWith(prefix) }

        if (!removedLegacy && !removedSched) return false

        prefs.edit()
            .putStringSet(KEY_PACKAGES, legacy)
            .putStringSet(KEY_APP_SCHEDULES, current)
            .apply()
        invalidate(KEY_APP_SCHEDULES)
        return true
    }

    // ------------------------------------------------------------------- lock

    /*
     * Lock-state changes use commit() rather than apply(): they are rare, tiny, and
     * security-critical. With apply(), killing the process right after locking
     * (e.g. via the recents screen) could lose the write and leave the vault unlocked.
     */

    fun lockForever() {
        prefs.edit()
            .putString(KEY_LOCK_MODE, LockMode.FOREVER.name)
            .remove(KEY_PWD_HASH)
            .remove(KEY_PWD_SALT)
            .commit()
        cachedLockMode = LockMode.FOREVER
    }

    /**
     * Note: runs 100k PBKDF2 iterations (roughly 0.3–1 s on a phone). Call from a
     * background thread to avoid freezing the UI.
     */
    fun lockWithUnreachableRandomPassword() {
        val rng = SecureRandom()
        val pwdChars = CharArray(32) {
            ALPHANUMERIC[rng.nextInt(ALPHANUMERIC.length)]
        }
        val salt = ByteArray(16)
        rng.nextBytes(salt)

        val hash = pbkdf2(pwdChars, salt)
        pwdChars.fill(' ')

        prefs.edit()
            .putString(KEY_LOCK_MODE, LockMode.RANDOM_PASSWORD.name)
            .putString(KEY_PWD_HASH, Base64.encodeToString(hash, Base64.NO_WRAP))
            .putString(KEY_PWD_SALT, Base64.encodeToString(salt, Base64.NO_WRAP))
            .commit()
        cachedLockMode = LockMode.RANDOM_PASSWORD
    }

    /** Same cost note as [lockWithUnreachableRandomPassword]: call off the main thread. */
    fun tryUnlockWithPassword(attempt: String): Boolean {
        if (getLockMode() != LockMode.RANDOM_PASSWORD) return false
        val savedHashB64 = prefs.getString(KEY_PWD_HASH, null) ?: return false
        val savedSaltB64 = prefs.getString(KEY_PWD_SALT, null) ?: return false

        val salt = Base64.decode(savedSaltB64, Base64.NO_WRAP)
        val expectedHash = Base64.decode(savedHashB64, Base64.NO_WRAP)
        val attemptChars = attempt.toCharArray()
        val attemptHash = try {
            pbkdf2(attemptChars, salt)
        } finally {
            attemptChars.fill(' ')
        }

        // Constant-time comparison
        if (MessageDigest.isEqual(expectedHash, attemptHash)) {
            prefs.edit()
                .putString(KEY_LOCK_MODE, LockMode.NONE.name)
                .remove(KEY_PWD_HASH)
                .remove(KEY_PWD_SALT)
                .commit()
            cachedLockMode = LockMode.NONE
            return true
        }
        return false
    }

    private fun pbkdf2(chars: CharArray, salt: ByteArray): ByteArray {
        val spec = PBEKeySpec(chars, salt, 100_000, 256)
        return try {
            SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
        } finally {
            spec.clearPassword()
        }
    }
}
