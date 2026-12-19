# `network` semantic conventions

Generated from Nami's pinned Weaver registry. Do not edit.

## Attributes

| Key | Type | Stability | Deprecated | Brief | Examples | Annotations |
| --- | --- | --- | --- | --- | --- | --- |
| `network.carrier.icc` | `string` | development |  | The ISO 3166-1 alpha-2 2-character country code associated with the mobile carrier network. | `"DE"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.carrier.mcc` | `string` | development |  | The mobile carrier country code. | `"310"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.carrier.mnc` | `string` | development |  | The mobile carrier network code. | `"001"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.carrier.name` | `string` | development |  | The name of the mobile carrier. | `"sprint"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.connection.state` | `enum` | release_candidate |  | The state of network connection | `"close_wait"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.connection.subtype` | `enum` | development |  | This describes more details regarding the connection.type. It may be the type of cell technology connection, but it could be used for describing details about a Wi-Fi connection. | `"LTE"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.connection.type` | `enum` | development |  | The internet connection type. | `"wifi"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.interface.name` | `string` | release_candidate |  | The network interface name. | `"lo"`, `"eth0"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.io.direction` | `enum` | release_candidate |  | The direction of traffic from the perspective of the observing host's physical or virtual network interface. It should not be used to represent the logical direction of a stateful connection or network flow. | `"transmit"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.address` | `string` | stable |  | Local address of the network connection - IP address or UNIX domain socket name. | `"10.1.2.80"`, `"/tmp/my.sock"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.as.number` | `int` | development |  | The [Autonomous System Number (ASN)](https://www.iana.org/assignments/as-numbers/as-numbers.xhtml) associated with the local IP address. | `64496`, `15169` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.as.organization` | `string` | development |  | The name of the organization associated with the autonomous system of the local IP address. | `"Example Networks Inc."`, `"Google LLC"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.mac.address` | `string` | development |  | Local Media Access Control (MAC) address of the network connection. | `"00-00-5E-00-53-23"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.port` | `int` | stable |  | Local port number of the network connection. | `65123` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.local.prefix` | `string` | development |  | The IP prefix associated with the local IP address, in CIDR notation. | `"192.0.2.0/24"`, `"2001:db8::/32"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.address` | `string` | stable |  | Peer address of the network connection - IP address or UNIX domain socket name. | `"10.1.2.80"`, `"/tmp/my.sock"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.as.number` | `int` | development |  | The [Autonomous System Number (ASN)](https://www.iana.org/assignments/as-numbers/as-numbers.xhtml) associated with the peer IP address. | `64496`, `15169` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.as.organization` | `string` | development |  | The name of the organization associated with the autonomous system of the peer IP address. | `"Example Networks Inc."`, `"Google LLC"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.mac.address` | `string` | development |  | Peer Media Access Control (MAC) address of the network connection. | `"00-00-5E-00-53-23"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.port` | `int` | stable |  | Peer port number of the network connection. | `65123` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.peer.prefix` | `string` | development |  | The IP prefix associated with the peer IP address, in CIDR notation. | `"192.0.2.0/24"`, `"2001:db8::/32"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.protocol.name` | `string` | stable |  | [OSI application layer](https://wikipedia.org/wiki/Application_layer) or non-OSI equivalent. | `"amqp"`, `"http"`, `"mqtt"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.protocol.version` | `string` | stable |  | The actual version of the protocol used for network communication. | `"1.1"`, `"2"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.transport` | `enum` | stable |  | [OSI transport layer](https://wikipedia.org/wiki/Transport_layer), [IANA protocol number](https://www.iana.org/assignments/protocol-numbers) keyword for IP packets, or [inter-process communication method](https://wikipedia.org/wiki/Inter-process_communication). | `"tcp"`, `"udp"`, `"icmp"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |
| `network.type` | `enum` | stable |  | [EtherType](https://wikipedia.org/wiki/EtherType) of the observed frame, or [OSI network layer](https://wikipedia.org/wiki/Network_layer) / non-OSI equivalent for non-Ethernet networks. | `"ipv4"`, `"ipv6"`, `"arp"` | `nami.source_schema`: `"https://opentelemetry.io/schemas/semconv-dev/1.46.0-dev"` |

### `network.connection.state` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `close_wait` | release_candidate |  | `close_wait`. |
| `closed` | release_candidate |  | `closed`. |
| `closing` | release_candidate |  | `closing`. |
| `established` | release_candidate |  | `established`. |
| `fin_wait_1` | release_candidate |  | `fin_wait_1`. |
| `fin_wait_2` | release_candidate |  | `fin_wait_2`. |
| `last_ack` | release_candidate |  | `last_ack`. |
| `listen` | release_candidate |  | `listen`. |
| `syn_received` | release_candidate |  | `syn_received`. |
| `syn_sent` | release_candidate |  | `syn_sent`. |
| `time_wait` | release_candidate |  | `time_wait`. |

### `network.connection.subtype` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `cdma` | development |  | CDMA |
| `cdma2000_1xrtt` | development |  | CDMA2000 1XRTT |
| `edge` | development |  | EDGE |
| `ehrpd` | development |  | EHRPD |
| `evdo_0` | development |  | EVDO Rel. 0 |
| `evdo_a` | development |  | EVDO Rev. A |
| `evdo_b` | development |  | EVDO Rev. B |
| `gprs` | development |  | GPRS |
| `gsm` | development |  | GSM |
| `hsdpa` | development |  | HSDPA |
| `hspa` | development |  | HSPA |
| `hspap` | development |  | HSPAP |
| `hsupa` | development |  | HSUPA |
| `iden` | development |  | IDEN |
| `iwlan` | development |  | IWLAN |
| `lte` | development |  | LTE |
| `lte_ca` | development |  | LTE CA |
| `nr` | development |  | 5G NR (New Radio) |
| `nrnsa` | development |  | 5G NRNSA (New Radio Non-Standalone) |
| `td_scdma` | development |  | TD-SCDMA |
| `umts` | development |  | UMTS |

### `network.connection.type` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `cell` | development |  | `cell`. |
| `unavailable` | development |  | `unavailable`. |
| `unknown` | development |  | `unknown`. |
| `wifi` | development |  | Wi-Fi |
| `wired` | development |  | `wired`. |

### `network.io.direction` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `receive` | release_candidate |  | `receive`. |
| `transmit` | release_candidate |  | `transmit`. |

### `network.transport` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `ah` | development |  | IPsec AH (IANA protocol 51) |
| `dccp` | development |  | DCCP (IANA protocol 33) |
| `eigrp` | development |  | EIGRP (IANA protocol 88) |
| `esp` | development |  | IPsec ESP (IANA protocol 50) |
| `gre` | development |  | GRE (IANA protocol 47) |
| `icmp` | development |  | ICMP (IANA protocol 1) |
| `igmp` | development |  | IGMP (IANA protocol 2) |
| `ipv4` | development |  | IPv4 encapsulation / IP-in-IP (IANA protocol 4). |
| `ipv6` | development |  | IPv6 encapsulation (IANA protocol 41). |
| `ipv6-icmp` | development |  | ICMPv6 (IANA protocol 58, keyword IPv6-ICMP) |
| `ospfigp` | development |  | OSPF (IANA protocol 89, keyword OSPFIGP) |
| `pim` | development |  | PIM (IANA protocol 103) |
| `pipe` | stable |  | Named or anonymous pipe. Not IANA protocol 131 (Private IP Encapsulation within IP). |
| `quic` | stable |  | QUIC transport protocol. Not an IANA protocol number; QUIC typically runs over UDP. |
| `sctp` | development |  | SCTP (IANA protocol 132) |
| `tcp` | stable |  | TCP (IANA protocol 6) |
| `udp` | stable |  | UDP (IANA protocol 17) |
| `unix` | stable |  | UNIX domain socket |
| `vrrp` | development |  | VRRP (IANA protocol 112) |

### `network.type` values

| Value | Stability | Deprecated | Brief |
| --- | --- | --- | --- |
| `arp` | development |  | Address Resolution Protocol (ARP). EtherType 0x0806. |
| `ethernet` | development |  | Transparent Ethernet Bridging. EtherType 0x6558. |
| `fcoe` | development |  | Fibre Channel over Ethernet (FCoE). EtherType 0x8906. |
| `ipv4` | stable |  | IPv4 (EtherType 0x0800) |
| `ipv6` | stable |  | IPv6 (EtherType 0x86DD) |
| `loopback` | development |  | Loopback. EtherType 0x9000. |
| `macsec` | development |  | IEEE 802.1AE MACsec. EtherType 0x88E5. |
| `mvrp` | development |  | Multiple VLAN Registration Protocol (MVRP). EtherType 0x88F5. |
| `pbb` | development |  | Provider Backbone Bridging instance tag. EtherType 0x88E7. |
| `qinq` | development |  | IEEE 802.1ad / 802.1Q Service VLAN Tag (S-Tag). EtherType 0x88A8. |
| `roce` | development |  | RDMA over Converged Ethernet (RoCE). EtherType 0x8915. |
| `vlan` | development |  | IEEE 802.1Q Customer VLAN Tag (C-Tag). EtherType 0x8100. |

## Metrics

| Name | Instrument | Unit | Stability | Deprecated | Brief |
| --- | --- | --- | --- | --- | --- |
