package com.ironlock.blocker.receiver

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.VpnService
import android.util.Log
import androidx.core.content.ContextCompat
import com.ironlock.blocker.data.BlockStorage
import com.ironlock.blocker.vpn.BlockerVpnService

/**
 * Restarts the blocking VPN after a reboot and after IronLock itself is updated.
 *
 * - LOCKED_BOOT_COMPLETED was removed: it is only delivered to direct-boot-aware
 *   receivers, and before first unlock our SharedPreferences are not readable anyway.
 * - MY_PACKAGE_REPLACED was added: installing an update kills the running VPN, and
 *   without this it stayed off until the next reboot.
 */
class BootReceiver : BroadcastReceiver() {

    override fun onReceive(context: Context, intent: Intent) {
        when (intent.action) {
            Intent.ACTION_BOOT_COMPLETED,
            Intent.ACTION_MY_PACKAGE_REPLACED -> restartVpnIfNeeded(context, intent.action)
        }
    }

    private fun restartVpnIfNeeded(context: Context, reason: String?) {
        val storage = BlockStorage(context)
        if (!storage.shouldVpnRun()) return
        // prepare() != null means VPN consent was revoked; we cannot show UI from here.
        if (VpnService.prepare(context) != null) return

        val vpnIntent = Intent(context, BlockerVpnService::class.java)
            .setAction(BlockerVpnService.ACTION_START)
        try {
            ContextCompat.startForegroundService(context, vpnIntent)
        } catch (e: Exception) {
            // ForegroundServiceStartNotAllowedException / SecurityException on some OEM builds.
            Log.w("IronLock", "Could not restart VPN after $reason", e)
        }
    }
}
