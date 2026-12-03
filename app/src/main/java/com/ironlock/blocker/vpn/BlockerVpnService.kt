package com.ironlock.blocker.vpn

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Intent
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import androidx.core.app.NotificationCompat
import com.ironlock.blocker.data.BlockStorage
import com.ironlock.blocker.ui.MainActivity
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.util.Collections
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

class BlockerVpnService : VpnService() {

    companion object {
        const val ACTION_START = "com.ironlock.blocker.START_VPN"
        const val ACTION_STOP = "com.ironlock.blocker.STOP_VPN"
        private const val CHANNEL_ID = "ironlock_vpn_channel"
        private const val NOTIF_ID = 1001

        private const val UPSTREAM_IP = "1.1.1.1"
        private const val DOT_HOSTNAME = "cloudflare-dns.com"
        private const val DOT_PORT = 853
        private const val TIMEOUT_MS = 2500

        /** Reuse a DoT connection only if it was used recently (servers drop idle connections). */
        private const val DOT_IDLE_REUSE_MS = 20_000L
        /** After DoT fails (e.g. Wi-Fi blocks port 853), go straight to UDP for this long. */
        private const val DOT_BACKOFF_MS = 60_000L

        private const val DNS_WORKERS = 4
        private const val DNS_QUEUE = 256

        @Volatile
        var isRunning: Boolean = false
    }

    private var vpnInterface: ParcelFileDescriptor? = null
    private var workerThread: Thread? = null
    private lateinit var storage: BlockStorage

    /**
     * Bounded pool. The old unbounded cached pool spawned a new thread (and a new TLS
     * handshake) for every lookup, so a burst of page loads could create dozens of threads.
     * When the queue is full the oldest pending query is dropped; the client will retry it.
     */
    private val dnsExecutor = ThreadPoolExecutor(
        DNS_WORKERS, DNS_WORKERS,
        30L, TimeUnit.SECONDS,
        ArrayBlockingQueue(DNS_QUEUE),
        { r -> Thread(r, "IronLockDns").apply { isDaemon = true } },
        ThreadPoolExecutor.DiscardOldestPolicy()
    ).apply { allowCoreThreadTimeOut(true) }

    private val sslFactory: SSLSocketFactory by lazy { SSLSocketFactory.getDefault() as SSLSocketFactory }

    /** One persistent DoT connection per worker thread; tracked so onDestroy can close them. */
    private val openConnections = Collections.synchronizedSet(HashSet<DotConnection>())
    private val dotConnection = ThreadLocal.withInitial { DotConnection().also { openConnections.add(it) } }

    @Volatile
    private var dotDisabledUntil = 0L

    override fun onCreate() {
        super.onCreate()
        storage = BlockStorage(this)
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP && !storage.isVaultLocked()) {
            stopVpn()
            return START_NOT_STICKY
        }
        startForeground(NOTIF_ID, buildNotification())
        if (!startVpn()) {
            // establish() returns null when VPN consent was revoked: don't sit in the
            // foreground with a notification while filtering nothing.
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
            return START_NOT_STICKY
        }
        return START_STICKY
    }

    /** @return true if the tunnel is up. */
    private fun startVpn(): Boolean {
        if (vpnInterface != null) return true

        val builder = Builder()
            .setSession("IronLock Encrypted DNS Shield")
            .addAddress("10.0.0.2", 32)
            .addDnsServer("10.0.0.1")
            .addRoute("10.0.0.1", 32)
            .setMtu(1500)

        val excludedApps = listOf(
            packageName,
            "net.one97.paytm",                        // Paytm
            "com.sbi.lotusintouch",                   // YONO SBI
            "com.sbi.SBIFreedomPlus",                 // YONO Lite SBI
            "com.google.android.apps.nbu.paisa.user", // Google Pay
            "com.phonepe.app",                        // PhonePe
            "in.org.npci.upiapp"                      // BHIM
        )
        excludedApps.forEach { pkg ->
            runCatching { builder.addDisallowedApplication(pkg) }
        }

        vpnInterface = builder.establish() ?: return false
        isRunning = true
        storage.setVpnShouldRun(true)

        workerThread = Thread { runPacketLoop() }.apply {
            name = "IronLockVpnLoop"
            start()
        }
        return true
    }

    private fun runPacketLoop() {
        val pfd = vpnInterface ?: return
        val input = FileInputStream(pfd.fileDescriptor)
        val output = FileOutputStream(pfd.fileDescriptor)
        val packet = ByteArray(32767)

        while (isRunning && !Thread.currentThread().isInterrupted) {
            val len = try {
                input.read(packet)
            } catch (_: IOException) {
                break // interface closed
            }
            if (len <= 0) continue

            // A single malformed packet must never kill the loop: if it did, the VPN would stay
            // "connected" while answering no DNS at all, cutting off the whole phone's internet.
            try {
                val query = DnsPacketParser.parseDnsQuery(packet, len) ?: continue
                if (storage.isDomainBlocked(query.domain)) {
                    val nxResponse = DnsPacketParser.buildNxDomainResponse(packet, query)
                    synchronized(output) { output.write(nxResponse) }
                } else {
                    val dnsPayload = packet.copyOfRange(
                        query.udpPayloadOffset,
                        query.udpPayloadOffset + query.udpPayloadLen
                    )
                    dnsExecutor.execute { resolveAndReply(dnsPayload, query, output) }
                }
            } catch (_: Exception) {
            }
        }
        isRunning = false
    }

    private fun resolveAndReply(
        dnsPayload: ByteArray,
        query: DnsPacketParser.DnsQueryInfo,
        output: FileOutputStream
    ) {
        val response = resolve(dnsPayload) ?: return
        val ipPacket = DnsPacketParser.buildUdpIpResponse(
            srcIp = query.dstIp,
            dstIp = query.srcIp,
            srcPort = query.dstPort,
            dstPort = query.srcPort,
            udpPayload = response
        )
        runCatching { synchronized(output) { output.write(ipPacket) } }
    }

    /** DNS-over-TLS first (reusing this thread's connection), protected UDP as fallback. */
    private fun resolve(dnsPayload: ByteArray): ByteArray? {
        if (SystemClock.elapsedRealtime() >= dotDisabledUntil) {
            try {
                return dotConnection.get()!!.exchange(dnsPayload)
            } catch (_: Exception) {
                dotDisabledUntil = SystemClock.elapsedRealtime() + DOT_BACKOFF_MS
            }
        }
        return resolveUdp(dnsPayload)
    }

    /**
     * A persistent DNS-over-TLS connection (RFC 7858 allows many queries per connection).
     * Previously every lookup paid for TCP connect + full TLS handshake (~3 round trips and
     * noticeable CPU); now that happens once and later lookups take a single round trip.
     */
    private inner class DotConnection {
        private var socket: SSLSocket? = null
        private var input: DataInputStream? = null
        private var output: DataOutputStream? = null
        private var lastUsed = 0L

        fun exchange(query: ByteArray): ByteArray {
            val fresh = SystemClock.elapsedRealtime() - lastUsed < DOT_IDLE_REUSE_MS
            if (socket != null && fresh) {
                try {
                    return send(query)
                } catch (_: IOException) {
                    close() // server closed the idle connection; reconnect once below
                }
            } else {
                close()
            }
            connect()
            return send(query)
        }

        private fun connect() {
            val base = Socket()
            try {
                protect(base)
                base.tcpNoDelay = true
                base.connect(InetSocketAddress(UPSTREAM_IP, DOT_PORT), TIMEOUT_MS)
                base.soTimeout = TIMEOUT_MS
                val ssl = sslFactory.createSocket(base, DOT_HOSTNAME, DOT_PORT, true) as SSLSocket
                ssl.startHandshake()
                // SSLSocket checks the certificate chain but NOT the hostname. Without this,
                // any valid certificate for any site would be accepted (MITM risk).
                if (!HttpsURLConnection.getDefaultHostnameVerifier().verify(DOT_HOSTNAME, ssl.session)) {
                    runCatching { ssl.close() }
                    throw IOException("DoT certificate does not match $DOT_HOSTNAME")
                }
                socket = ssl
                input = DataInputStream(ssl.inputStream.buffered())
                output = DataOutputStream(ssl.outputStream.buffered())
            } catch (e: Exception) {
                runCatching { base.close() }
                throw e
            }
        }

        private fun send(query: ByteArray): ByteArray {
            val out = output ?: throw IOException("not connected")
            val inp = input ?: throw IOException("not connected")
            out.writeShort(query.size)
            out.write(query)
            out.flush()
            val respLen = inp.readUnsignedShort()
            val resp = ByteArray(respLen)
            inp.readFully(resp)
            if (respLen < 2 || resp[0] != query[0] || resp[1] != query[1]) {
                close()
                throw IOException("DNS transaction ID mismatch")
            }
            lastUsed = SystemClock.elapsedRealtime()
            return resp
        }

        fun close() {
            runCatching { socket?.close() }
            socket = null
            input = null
            output = null
        }
    }

    private fun resolveUdp(dnsPayload: ByteArray): ByteArray? {
        var socket: DatagramSocket? = null
        return try {
            socket = DatagramSocket()
            protect(socket)
            socket.soTimeout = TIMEOUT_MS
            val upstream = InetAddress.getByName(UPSTREAM_IP)
            socket.send(DatagramPacket(dnsPayload, dnsPayload.size, upstream, 53))

            val respBuf = ByteArray(4096)
            val inPacket = DatagramPacket(respBuf, respBuf.size)
            socket.receive(inPacket)
            if (inPacket.length < 2 || respBuf[0] != dnsPayload[0] || respBuf[1] != dnsPayload[1]) {
                null
            } else {
                respBuf.copyOf(inPacket.length)
            }
        } catch (_: Exception) {
            null
        } finally {
            socket?.close()
        }
    }

    private fun stopVpn() {
        storage.setVpnShouldRun(false)
        teardown()
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    private fun teardown() {
        isRunning = false
        workerThread?.interrupt()
        workerThread = null
        runCatching { vpnInterface?.close() }
        vpnInterface = null
        synchronized(openConnections) {
            openConnections.forEach { it.close() }
            openConnections.clear()
        }
    }

    /** Called when the user disconnects the VPN in system settings or another VPN takes over. */
    override fun onRevoke() {
        teardown()
        super.onRevoke()
    }

    override fun onDestroy() {
        teardown()
        dnsExecutor.shutdownNow()
        super.onDestroy()
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "IronLock Shield",
                NotificationManager.IMPORTANCE_LOW
            )
            getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
        }
    }

    private fun buildNotification(): Notification {
        val pi = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("IronLock Shield Active (DNS-over-TLS)")
            .setContentText("Filtering blocked sites across all browsers & Incognito.")
            .setSmallIcon(android.R.drawable.ic_lock_lock)
            .setContentIntent(pi)
            .setOngoing(true)
            .build()
    }
}
