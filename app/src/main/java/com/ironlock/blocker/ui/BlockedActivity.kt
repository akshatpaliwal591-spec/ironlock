package com.ironlock.blocker.ui

import android.content.Intent
import android.os.Bundle
import androidx.appcompat.app.AppCompatActivity
import com.ironlock.blocker.databinding.ActivityBlockedBinding

class BlockedActivity : AppCompatActivity() {

    companion object {
        const val EXTRA_IS_WEBSITE = "extra_is_website"
        const val EXTRA_TARGET = "extra_target"
        const val EXTRA_NOTE = "extra_note"
    }

    private lateinit var binding: ActivityBlockedBinding

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityBlockedBinding.inflate(layoutInflater)
        setContentView(binding.root)
        bindIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        bindIntent(intent)
    }

    private fun bindIntent(intent: Intent?) {
        val isWebsite = intent?.getBooleanExtra(EXTRA_IS_WEBSITE, true) ?: true
        val target = intent?.getStringExtra(EXTRA_TARGET) ?: "Restricted Target"
        val customNote = intent?.getStringExtra(EXTRA_NOTE)

        if (isWebsite) {
            binding.tvBlockedBadge.text = "WEBSITE BLOCKED"
            binding.tvBlockedTitle.text = "Access Denied"
            binding.tvBlockedTarget.text = target
            binding.tvBlockedSubtitle.text =
                "This domain is blocked by IronLock across all browsers and Incognito tabs. Your browser is still open—tap below to continue browsing other sites."
            binding.btnPrimaryAction.text = "Return to Browser"
            binding.btnPrimaryAction.setOnClickListener {
                finish()
            }
        } else {
            binding.tvBlockedBadge.text = "APPLICATION BLOCKED"
            binding.tvBlockedTitle.text = "App Restricted"
            binding.tvBlockedTarget.text = target
            binding.tvBlockedSubtitle.text = customNote
                ?: "This application is locked in your IronLock vault and cannot be launched."
            binding.btnPrimaryAction.text = "Return to Home Screen"
            binding.btnPrimaryAction.setOnClickListener {
                val home = Intent(Intent.ACTION_MAIN).apply {
                    addCategory(Intent.CATEGORY_HOME)
                    flags = Intent.FLAG_ACTIVITY_NEW_TASK
                }
                startActivity(home)
                finish()
            }
        }
    }
}
