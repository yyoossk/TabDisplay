package com.yyoossk.tabdisplay

import android.content.Context
import android.net.wifi.WifiManager
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress

/** PC を起こす（Wake-on-LAN の合図を LAN 全体に送る） */
object WakeOnLan {
    fun send(macs: List<String>, hosts: List<String>) {
        Thread {
            for (mac in macs) {
                val m = try { mac.chunked(2).map { it.toInt(16).toByte() }.toByteArray() } catch (_: Exception) { continue }
                if (m.size != 6) continue
                val pkt = ByteArray(6 + 16 * 6)
                for (i in 0 until 6) pkt[i] = 0xFF.toByte()
                for (i in 0 until 16) System.arraycopy(m, 0, pkt, 6 + i * 6, 6)
                // 全体あて と、前につないだ IP の同じネットワークあて（x.x.x.255）
                val dests = ArrayList<String>()
                dests.add("255.255.255.255")
                for (h in hosts) {
                    val p = h.split('.')
                    if (p.size == 4) dests.add("${p[0]}.${p[1]}.${p[2]}.255")
                }
                try {
                    DatagramSocket().use { s ->
                        s.broadcast = true
                        repeat(3) {
                            for (d in dests.distinct()) {
                                for (port in intArrayOf(9, 7)) {
                                    try { s.send(DatagramPacket(pkt, pkt.size, InetAddress.getByName(d), port)) } catch (_: Exception) {}
                                }
                            }
                            Thread.sleep(200)
                        }
                    }
                } catch (_: Exception) {}
            }
        }.start()
    }
}

/**
 * PC からの「呼び出し」を待つ（PC のトレイの「タブレットを呼ぶ」）。
 * アプリが開いている間だけ。呼ばれたら、その PC の ID を知らせる。
 */
class CallListener(private val ctx: Context, private val onCall: (pcId: String) -> Unit) {
    @Volatile private var running = false
    private var socket: DatagramSocket? = null
    private var lock: WifiManager.MulticastLock? = null

    fun start() {
        if (running) return
        running = true
        try {
            val wm = ctx.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
            lock = wm.createMulticastLock("tabdisplay-call").apply { setReferenceCounted(false); acquire() }
        } catch (_: Exception) {}
        Thread {
            try {
                val s = DatagramSocket(null).apply { reuseAddress = true; bind(InetSocketAddress(PORT)) }
                socket = s
                val buf = ByteArray(1024)
                while (running) {
                    val p = DatagramPacket(buf, buf.size)
                    s.receive(p)
                    try {
                        val j = JSONObject(String(p.data, 0, p.length, Charsets.UTF_8))
                        if (j.optString("app") == "tabdisplay" && j.has("call")) onCall(j.getString("call"))
                    } catch (_: Exception) {}
                }
            } catch (_: Exception) {
            } finally { try { socket?.close() } catch (_: Exception) {} }
        }.apply { isDaemon = true }.start()
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Exception) {}
        try { lock?.release() } catch (_: Exception) {}
    }

    companion object { const val PORT = 38503 }
}
