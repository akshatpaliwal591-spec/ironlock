package com.ironlock.blocker.vpn

import java.nio.ByteBuffer

object DnsPacketParser {

    data class DnsQueryInfo(
        val domain: String,
        val ipHeaderLen: Int,
        val udpPayloadOffset: Int,
        val udpPayloadLen: Int,
        val srcIp: ByteArray,
        val dstIp: ByteArray,
        val srcPort: Int,
        val dstPort: Int,
        val dnsTransactionId: ByteArray,
        /** Absolute offset in the packet just past the first question (QNAME + QTYPE + QCLASS). */
        val questionEndOffset: Int = -1
    )

    fun parseDnsQuery(packet: ByteArray, length: Int): DnsQueryInfo? {
        if (length < 28 || length > packet.size) return null
        val version = (packet[0].toInt() ushr 4) and 0x0F
        if (version != 4) return null

        val ihl = (packet[0].toInt() and 0x0F) * 4
        if (ihl < 20 || length < ihl + 8 + 12) return null

        val protocol = packet[9].toInt() and 0xFF
        if (protocol != 17) return null

        val dstPort = ((packet[ihl + 2].toInt() and 0xFF) shl 8) or (packet[ihl + 3].toInt() and 0xFF)
        if (dstPort != 53) return null
        val srcPort = ((packet[ihl].toInt() and 0xFF) shl 8) or (packet[ihl + 1].toInt() and 0xFF)

        val udpPayloadOffset = ihl + 8
        val udpPayloadLen = length - udpPayloadOffset
        if (udpPayloadLen < 12) return null

        // Ignore anything that is not a standard query with at least one question.
        val isResponse = (packet[udpPayloadOffset + 2].toInt() and 0x80) != 0
        val qdCount = ((packet[udpPayloadOffset + 4].toInt() and 0xFF) shl 8) or
            (packet[udpPayloadOffset + 5].toInt() and 0xFF)
        if (isResponse || qdCount == 0) return null

        val qName = extractQName(packet, udpPayloadOffset + 12, length) ?: return null
        val questionEnd = qName.second + 4 // QTYPE (2) + QCLASS (2)
        if (questionEnd > length) return null

        return DnsQueryInfo(
            domain = qName.first,
            ipHeaderLen = ihl,
            udpPayloadOffset = udpPayloadOffset,
            udpPayloadLen = udpPayloadLen,
            srcIp = packet.copyOfRange(12, 16),
            dstIp = packet.copyOfRange(16, 20),
            srcPort = srcPort,
            dstPort = dstPort,
            dnsTransactionId = packet.copyOfRange(udpPayloadOffset, udpPayloadOffset + 2),
            questionEndOffset = questionEnd
        )
    }

    /** Returns (lower-cased name, offset just past the terminating zero label). */
    private fun extractQName(packet: ByteArray, startOffset: Int, maxLen: Int): Pair<String, Int>? {
        val sb = StringBuilder(64)
        var idx = startOffset
        while (true) {
            if (idx >= maxLen) return null
            val labelLen = packet[idx].toInt() and 0xFF
            if (labelLen == 0) {
                idx += 1
                break
            }
            if (labelLen > 63 || idx + 1 + labelLen > maxLen) return null
            if (sb.isNotEmpty()) sb.append('.')
            for (i in idx + 1..idx + labelLen) {
                val c = packet[i].toInt() and 0x7F
                sb.append(if (c in 'A'.code..'Z'.code) (c + 32).toChar() else c.toChar())
            }
            idx += 1 + labelLen
            if (sb.length > 253) return null
        }
        return if (sb.isEmpty()) null else sb.toString() to idx
    }

    /**
     * Builds an NXDOMAIN reply containing only the header and the question.
     * The query's trailing EDNS (OPT) record is dropped: the old code zeroed ARCOUNT but left
     * those bytes in place, producing a malformed message some resolvers reject (and retry).
     */
    fun buildNxDomainResponse(queryPacket: ByteArray, query: DnsQueryInfo): ByteArray {
        val end = if (query.questionEndOffset > query.udpPayloadOffset) {
            query.questionEndOffset
        } else {
            query.udpPayloadOffset + query.udpPayloadLen
        }
        val dnsPayload = queryPacket.copyOfRange(query.udpPayloadOffset, end)
        dnsPayload[2] = ((dnsPayload[2].toInt() and 0x79) or 0x80).toByte() // QR=1, keep opcode + RD
        dnsPayload[3] = 0x83.toByte()                                        // RA=1, RCODE=NXDOMAIN
        dnsPayload[4] = 0; dnsPayload[5] = 1                                 // QDCOUNT = 1
        dnsPayload[6] = 0; dnsPayload[7] = 0
        dnsPayload[8] = 0; dnsPayload[9] = 0
        dnsPayload[10] = 0; dnsPayload[11] = 0

        return buildUdpIpResponse(
            srcIp = query.dstIp,
            dstIp = query.srcIp,
            srcPort = query.dstPort,
            dstPort = query.srcPort,
            udpPayload = dnsPayload
        )
    }

    fun buildUdpIpResponse(
        srcIp: ByteArray,
        dstIp: ByteArray,
        srcPort: Int,
        dstPort: Int,
        udpPayload: ByteArray
    ): ByteArray {
        val ipHeaderLen = 20
        val udpLen = 8 + udpPayload.size
        val totalLen = ipHeaderLen + udpLen
        val out = ByteArray(totalLen)
        val buf = ByteBuffer.wrap(out)

        buf.put(0x45.toByte())
        buf.put(0x00.toByte())
        buf.putShort(totalLen.toShort())
        buf.putShort(0)
        buf.putShort(0x4000.toShort())
        buf.put(64.toByte())
        buf.put(17.toByte())
        buf.putShort(0)
        buf.put(srcIp)
        buf.put(dstIp)

        val ipChecksum = computeChecksum(out, 0, ipHeaderLen)
        out[10] = ((ipChecksum ushr 8) and 0xFF).toByte()
        out[11] = (ipChecksum and 0xFF).toByte()

        buf.putShort(srcPort.toShort())
        buf.putShort(dstPort.toShort())
        buf.putShort(udpLen.toShort())
        buf.putShort(0) // UDP checksum optional over IPv4
        buf.put(udpPayload)

        return out
    }

    private fun computeChecksum(data: ByteArray, offset: Int, length: Int): Int {
        var sum = 0
        var i = offset
        while (i < offset + length - 1) {
            val word = ((data[i].toInt() and 0xFF) shl 8) or (data[i + 1].toInt() and 0xFF)
            sum += word
            i += 2
        }
        if (length % 2 != 0) {
            sum += (data[offset + length - 1].toInt() and 0xFF) shl 8
        }
        while ((sum ushr 16) != 0) {
            sum = (sum and 0xFFFF) + (sum ushr 16)
        }
        return sum.inv() and 0xFFFF
    }
}
