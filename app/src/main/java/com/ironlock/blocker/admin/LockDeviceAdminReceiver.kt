package com.ironlock.blocker.admin

import android.app.admin.DeviceAdminReceiver
import android.content.Context
import android.content.Intent

class LockDeviceAdminReceiver : DeviceAdminReceiver() {
    override fun onDisableRequested(context: Context, intent: Intent): CharSequence {
        return "IronLock protection is active. Disabling Device Admin is restricted."
    }
}
