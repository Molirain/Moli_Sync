package com.molirain.molisync.data

import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.Collections

/**
 * Enumerates locally reachable addresses so peers can attempt a direct
 * connection without any external discovery service. Only routable private
 * LAN/VPN IPv4 addresses are reported; cellular carrier interfaces, loopback,
 * and public addresses are skipped.
 */
object NetworkEndpoints {

    data class LocalAddress(val network: String, val ip: String, val priority: Int)

    fun candidates(port: Int): List<EndpointDto> {
        if (port !in 1..65535) {
            return emptyList()
        }

        val seen = HashSet<String>()
        val result = ArrayList<LocalAddress>()
        val interfaces = runCatching {
            Collections.list(NetworkInterface.getNetworkInterfaces())
        }.getOrDefault(emptyList())

        for (iface in interfaces) {
            val up = runCatching { iface.isUp && !iface.isLoopback }.getOrDefault(false)
            if (!up) {
                continue
            }
            val name = iface.name.lowercase()
            if (isUnreachableCellularOrDummy(name)) {
                continue
            }
            val ifaceIsVpn = isVpnInterface(name)

            for (address in Collections.list(iface.inetAddresses)) {
                if (address !is Inet4Address || address.isLoopbackAddress) {
                    continue
                }
                val isCgnat = isCarrierGradeNat(address)
                if (!address.isSiteLocalAddress && !isCgnat) {
                    continue
                }
                val ip = address.hostAddress ?: continue
                if (!seen.add(ip)) {
                    continue
                }
                val network = if (ifaceIsVpn || isCgnat) "vpn" else "lan"
                val priority = if (network == "lan") 100 else 50
                result.add(LocalAddress(network, ip, priority))
            }
        }

        return result
            .sortedWith(compareByDescending<LocalAddress> { it.priority }.thenBy { it.ip })
            .take(8)
            .map { EndpointDto(network = it.network, ip = it.ip, port = port, priority = it.priority) }
    }

    internal fun isVpnInterface(lowerName: String): Boolean =
        lowerName.startsWith("tun") ||
            lowerName.startsWith("ppp") ||
            lowerName.startsWith("wg") ||
            lowerName.contains("vpn") ||
            lowerName.contains("tailscale") ||
            lowerName.contains("zerotier")

    internal fun isUnreachableCellularOrDummy(lowerName: String): Boolean =
        lowerName.startsWith("rmnet") ||
            lowerName.startsWith("r_rmnet") ||
            lowerName.startsWith("v4-rmnet") ||
            lowerName.startsWith("ccmni") ||
            lowerName.startsWith("pdp") ||
            lowerName.startsWith("clat") ||
            lowerName.startsWith("dummy")

    /**
     * 100.64.0.0/10 is used by Tailscale and several carrier/VPN setups but is
     * not reported as a site-local address by the JDK.
     */
    private fun isCarrierGradeNat(address: Inet4Address): Boolean {
        val octets = address.address
        return octets.size == 4 &&
            (octets[0].toInt() and 0xFF) == 100 &&
            (octets[1].toInt() and 0xC0) == 64
    }
}
