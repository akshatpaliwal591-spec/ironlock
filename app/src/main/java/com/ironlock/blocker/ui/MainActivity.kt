package com.ironlock.blocker.ui

import android.Manifest
import android.app.Activity
import android.app.TimePickerDialog
import android.app.admin.DevicePolicyManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.text.TextUtils
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.EditText
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.ironlock.blocker.R
import com.ironlock.blocker.admin.LockDeviceAdminReceiver
import com.ironlock.blocker.data.AppBlockRule
import com.ironlock.blocker.data.BlockStorage
import com.ironlock.blocker.data.LockMode
import com.ironlock.blocker.databinding.ActivityMainBinding
import com.ironlock.blocker.databinding.ItemRuleBinding
import com.ironlock.blocker.service.AppBlockerAccessibilityService
import com.ironlock.blocker.vpn.BlockerVpnService

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private lateinit var storage: BlockStorage
    private lateinit var adapter: RulesAdapter

    private val vpnLauncher =
        registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
            if (result.resultCode == Activity.RESULT_OK) {
                startVpnService()
            }
            refreshStatus()
        }

    private val notifLauncher =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        storage = BlockStorage(this)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS)
                != PackageManager.PERMISSION_GRANTED
            ) {
                notifLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
        }

        adapter = RulesAdapter { item ->
            if (storage.isVaultLocked()) {
                Toast.makeText(this, "Vault is locked. Rules cannot be removed.", Toast.LENGTH_SHORT)
                    .show()
                return@RulesAdapter
            }
            if (item.isDomain) {
                storage.removeBlockedDomain(item.value)
            } else {
                storage.removeAppRule(item.value)
            }
            refreshRules()
        }

        binding.rvRules.layoutManager = LinearLayoutManager(this)
        binding.rvRules.adapter = adapter

        binding.btnToggleVpn.setOnClickListener {
            val prep = VpnService.prepare(this)
            if (prep != null) {
                vpnLauncher.launch(prep)
            } else {
                startVpnService()
            }
        }

        binding.btnAccessibility.setOnClickListener {
            startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
        }

        binding.btnDeviceAdmin.setOnClickListener {
            val comp = ComponentName(this, LockDeviceAdminReceiver::class.java)
            val intent = Intent(DevicePolicyManager.ACTION_ADD_DEVICE_ADMIN).apply {
                putExtra(DevicePolicyManager.EXTRA_DEVICE_ADMIN, comp)
                putExtra(
                    DevicePolicyManager.EXTRA_ADD_EXPLANATION,
                    "Prevents IronLock from being uninstalled while your strict blocklist is active."
                )
            }
            startActivity(intent)
        }

        binding.btnAddDomain.setOnClickListener {
            val raw = binding.etDomain.text.toString()
            if (storage.addBlockedDomain(raw)) {
                binding.etDomain.text.clear()
                refreshRules()
            } else {
                Toast.makeText(this, "Enter a valid domain like youtube.com", Toast.LENGTH_SHORT)
                    .show()
            }
        }

        binding.btnPickApp.setOnClickListener { showAppPickerDialog() }

        binding.btnLockForever.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Seal Vault Forever?")
                .setMessage(
                    "Once locked forever, existing blocked websites, apps, and schedules can NEVER be removed. " +
                        "You can still add new items later."
                )
                .setPositiveButton("Seal Forever") { _, _ ->
                    storage.lockForever()
                    refreshStatus()
                    refreshRules()
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        binding.btnLockRandomPwd.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Lock with Unreachable Key?")
                .setMessage(
                    "IronLock will generate a 32-character SecureRandom alphanumeric key, store only " +
                        "its PBKDF2-SHA256 hash, and immediately wipe the plaintext key from memory. " +
                        "Neither you nor anyone else can view or recover it."
                )
                .setPositiveButton("Generate & Seal") { _, _ ->
                    // 100k PBKDF2 iterations: keep it off the UI thread.
                    binding.btnLockRandomPwd.isEnabled = false
                    runInBackground(
                        work = { storage.lockWithUnreachableRandomPassword() },
                        onDone = {
                            binding.btnLockRandomPwd.isEnabled = true
                            refreshStatus()
                            refreshRules()
                        }
                    )
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        binding.btnAttemptUnlock.setOnClickListener {
            val input = EditText(this).apply { hint = "32-char alphanumeric key" }
            AlertDialog.Builder(this)
                .setTitle("Enter Vault Key")
                .setView(input)
                .setPositiveButton("Verify") { _, _ ->
                    val attempt = input.text.toString()
                    binding.btnAttemptUnlock.isEnabled = false
                    runInBackground(
                        work = { storage.tryUnlockWithPassword(attempt) },
                        onDone = { ok ->
                            binding.btnAttemptUnlock.isEnabled = true
                            if (ok) {
                                Toast.makeText(this, "Vault unlocked", Toast.LENGTH_SHORT).show()
                                refreshStatus()
                                refreshRules()
                            } else {
                                Toast.makeText(this, "Invalid cryptographic key", Toast.LENGTH_SHORT).show()
                            }
                        }
                    )
                }
                .setNegativeButton("Cancel", null)
                .show()
        }
    }

    override fun onResume() {
        super.onResume()
        refreshStatus()
        refreshRules()
    }

    /** Runs [work] on a background thread and delivers the result on the UI thread if the screen is still alive. */
    private fun <T> runInBackground(work: () -> T, onDone: (T) -> Unit) {
        Thread {
            val result = work()
            runOnUiThread {
                if (!isFinishing && !isDestroyed) onDone(result)
            }
        }.apply { name = "IronLockBg" }.start()
    }

    /** Shows a toast when a locked vault refused to change an existing rule. */
    private fun saveAppRule(appName: String, pkg: String, start: Int, end: Int, successMsg: String?) {
        if (storage.addOrUpdateAppRule(pkg, start, end)) {
            successMsg?.let { Toast.makeText(this, it, Toast.LENGTH_LONG).show() }
        } else {
            Toast.makeText(
                this,
                "Vault is locked: $appName's existing rule can only be made stricter (Always Blocked).",
                Toast.LENGTH_LONG
            ).show()
        }
        refreshRules()
    }

    private fun startVpnService() {
        val intent = Intent(this, BlockerVpnService::class.java).apply {
            action = BlockerVpnService.ACTION_START
        }
        ContextCompat.startForegroundService(this, intent)
        binding.btnToggleVpn.postDelayed({ refreshStatus() }, 400)
    }

    private fun refreshStatus() {
        val mode = storage.getLockMode()
        when (mode) {
            LockMode.NONE -> {
                binding.tvLockBanner.text = "VAULT UNLOCKED • CONFIGURE & TEST RULES"
                binding.tvLockBanner.setBackgroundResource(R.drawable.bg_status_pill_unlocked)
                binding.layoutLockButtons.visibility = View.VISIBLE
                binding.btnAttemptUnlock.visibility = View.GONE
            }
            LockMode.FOREVER -> {
                binding.tvLockBanner.text = "SEALED FOREVER • PERMANENT ENFORCEMENT"
                binding.tvLockBanner.setBackgroundResource(R.drawable.bg_status_pill_locked)
                binding.layoutLockButtons.visibility = View.GONE
                binding.btnAttemptUnlock.visibility = View.GONE
            }
            LockMode.RANDOM_PASSWORD -> {
                binding.tvLockBanner.text = "SEALED • UNREACHABLE 32-CHAR CRYPTO KEY"
                binding.tvLockBanner.setBackgroundResource(R.drawable.bg_status_pill_locked)
                binding.layoutLockButtons.visibility = View.GONE
                binding.btnAttemptUnlock.visibility = View.VISIBLE
            }
        }

        val activeColor = ContextCompat.getColor(this, R.color.emerald_active)
        val idleStroke = ContextCompat.getColor(this, R.color.card_stroke)

        val vpnUp = BlockerVpnService.isRunning
        binding.btnToggleVpn.text = if (vpnUp) {
            "✓  1. DNS-over-TLS VPN Filter: ACTIVE"
        } else {
            "○  1. Enable DNS-over-TLS VPN Filter"
        }
        binding.btnToggleVpn.strokeColor = ColorStateList.valueOf(if (vpnUp) activeColor else idleStroke)

        val accUp = isAccessibilityEnabled()
        binding.btnAccessibility.text = if (accUp) {
            "✓  2. Accessibility App & URL Guard: ACTIVE"
        } else {
            "○  2. Enable Accessibility App & URL Guard"
        }
        binding.btnAccessibility.strokeColor = ColorStateList.valueOf(if (accUp) activeColor else idleStroke)

        val admUp = isDeviceAdminActive()
        binding.btnDeviceAdmin.text = if (admUp) {
            "✓  3. Device Admin Uninstall Lock: ACTIVE"
        } else {
            "○  3. Enable Device Admin Uninstall Lock"
        }
        binding.btnDeviceAdmin.strokeColor = ColorStateList.valueOf(if (admUp) activeColor else idleStroke)
    }

    private fun refreshRules() {
        val items = mutableListOf<RuleItem>()
        storage.getBlockedDomains().sorted().forEach {
            items.add(
                RuleItem(
                    title = it,
                    subtitle = "Website • All Browsers & Incognito",
                    value = it,
                    isDomain = true
                )
            )
        }
        storage.getAppRules().forEach { rule ->
            val label = runCatching {
                val ai = packageManager.getApplicationInfo(rule.packageName, 0)
                packageManager.getApplicationLabel(ai).toString()
            }.getOrDefault(rule.packageName)

            val sub = if (rule.isScheduled) {
                val state = if (rule.isActiveNow()) "BLOCKED NOW" else "UNLOCKED NOW"
                "Daily ${rule.formatWindow()} • $state"
            } else {
                "App • Always Blocked (24/7)"
            }

            items.add(
                RuleItem(
                    title = label,
                    subtitle = sub,
                    value = rule.packageName,
                    isDomain = false
                )
            )
        }
        binding.tvRuleCount.text = "${items.size} active"
        binding.tvEmptyState.visibility = if (items.isEmpty()) View.VISIBLE else View.GONE
        adapter.submit(items, storage.isVaultLocked())
    }

    /**
     * Lists launchable apps only, loaded off the UI thread.
     * The old version loaded every installed package with GET_META_DATA and resolved each
     * label on the main thread, which freezes the screen for a second or more on phones
     * with many apps.
     */
    private fun showAppPickerDialog() {
        binding.btnPickApp.isEnabled = false
        runInBackground(
            work = {
                val pm = packageManager
                val launcherIntent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                pm.queryIntentActivities(launcherIntent, 0)
                    .asSequence()
                    .map { it.activityInfo.applicationInfo }
                    .filter { it.packageName != packageName }
                    .distinctBy { it.packageName }
                    .map { pm.getApplicationLabel(it).toString() to it.packageName }
                    .sortedBy { it.first.lowercase() }
                    .toList()
            },
            onDone = { apps ->
                binding.btnPickApp.isEnabled = true
                val labels = apps.map { "${it.first} (${it.second})" }.toTypedArray()
                AlertDialog.Builder(this)
                    .setTitle("Select App to Block")
                    .setItems(labels) { _, which ->
                        val (appName, pkg) = apps[which]
                        showBlockScheduleChoiceDialog(appName, pkg)
                    }
                    .setNegativeButton("Cancel", null)
                    .show()
            }
        )
    }

    private fun showBlockScheduleChoiceDialog(appName: String, pkg: String) {
        val options = arrayOf(
            "Always Blocked (24/7)",
            "Morning Focus (6:00 AM – 9:00 AM daily)",
            "Custom Daily Time Period (Pick Start & End)"
        )
        AlertDialog.Builder(this)
            .setTitle("Block Schedule for $appName")
            .setItems(options) { _, choice ->
                when (choice) {
                    0 -> saveAppRule(appName, pkg, -1, -1, null)
                    1 -> saveAppRule(
                        appName, pkg, 6 * 60, 9 * 60,
                        "$appName blocked 6:00 AM – 9:00 AM daily"
                    )
                    2 -> {
                        pickCustomSchedule(appName, pkg)
                    }
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun pickCustomSchedule(appName: String, pkg: String) {
        val startPicker = TimePickerDialog(
            this,
            { _, startHour, startMin ->
                val startTotal = startHour * 60 + startMin
                val endPicker = TimePickerDialog(
                    this,
                    { _, endHour, endMin ->
                        val endTotal = endHour * 60 + endMin
                        if (startTotal == endTotal) {
                            Toast.makeText(
                                this,
                                "Start and end time must be different.",
                                Toast.LENGTH_SHORT
                            ).show()
                        } else {
                            val win = "${AppBlockRule.formatMinutes(startTotal)} – ${AppBlockRule.formatMinutes(endTotal)}"
                            saveAppRule(appName, pkg, startTotal, endTotal, "$appName blocked $win daily")
                        }
                    },
                    (startHour + 3) % 24,
                    startMin,
                    false
                )
                endPicker.setTitle("Select UNLOCK (End) Time for $appName")
                endPicker.show()
            },
            6,
            0,
            false
        )
        startPicker.setTitle("Select BLOCK (Start) Time for $appName")
        startPicker.show()
    }

    private fun isAccessibilityEnabled(): Boolean {
        val expected = ComponentName(this, AppBlockerAccessibilityService::class.java).flattenToString()
        val enabledServices = Settings.Secure.getString(
            contentResolver,
            Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES
        ) ?: return false
        val splitter = TextUtils.SimpleStringSplitter(':')
        splitter.setString(enabledServices)
        while (splitter.hasNext()) {
            if (splitter.next().equals(expected, ignoreCase = true)) return true
        }
        return false
    }

    private fun isDeviceAdminActive(): Boolean {
        val dpm = getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager
        return dpm.isAdminActive(ComponentName(this, LockDeviceAdminReceiver::class.java))
    }

    data class RuleItem(
        val title: String,
        val subtitle: String,
        val value: String,
        val isDomain: Boolean
    )

    class RulesAdapter(
        private val onRemove: (RuleItem) -> Unit
    ) : RecyclerView.Adapter<RulesAdapter.VH>() {

        private var items: List<RuleItem> = emptyList()
        private var locked: Boolean = false

        fun submit(newItems: List<RuleItem>, isLocked: Boolean) {
            items = newItems
            locked = isLocked
            notifyDataSetChanged()
        }

        class VH(val binding: ItemRuleBinding) : RecyclerView.ViewHolder(binding.root)

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val b = ItemRuleBinding.inflate(LayoutInflater.from(parent.context), parent, false)
            return VH(b)
        }

        override fun onBindViewHolder(holder: VH, position: Int) {
            val item = items[position]
            holder.binding.tvRuleTitle.text = item.title
            holder.binding.tvRuleType.text = item.subtitle
            holder.binding.btnRemoveRule.visibility = if (locked) View.GONE else View.VISIBLE
            holder.binding.tvLockedBadge.visibility = if (locked) View.VISIBLE else View.GONE
            holder.binding.btnRemoveRule.setOnClickListener { onRemove(item) }
        }

        override fun getItemCount(): Int = items.size
    }
}
