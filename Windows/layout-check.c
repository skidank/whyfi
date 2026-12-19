// Compile-time check that the offsets WlanLayout.cs hard-codes match the Windows SDK's wlanapi.h (x64).
// CI compiles this with clang on the Windows runner; a mismatch fails the build. Keep in step with
// Windows/WhyFi.Shared/WlanLayout.cs.
#include <windows.h>
#include <wlanapi.h>
#include <stddef.h>

#define CHECK(expr) _Static_assert(expr, #expr)

CHECK(sizeof(WLAN_BSS_ENTRY) == 360);
CHECK(offsetof(WLAN_BSS_LIST, wlanBssEntries) == 8);
CHECK(offsetof(WLAN_BSS_ENTRY, dot11Ssid) == 0);
CHECK(offsetof(DOT11_SSID, ucSSID) == 4);
CHECK(offsetof(WLAN_BSS_ENTRY, dot11Bssid) == 40);
CHECK(offsetof(WLAN_BSS_ENTRY, dot11BssPhyType) == 52);
CHECK(offsetof(WLAN_BSS_ENTRY, lRssi) == 56);
CHECK(offsetof(WLAN_BSS_ENTRY, usBeaconPeriod) == 66);
CHECK(offsetof(WLAN_BSS_ENTRY, ullHostTimestamp) == 80);
CHECK(offsetof(WLAN_BSS_ENTRY, ulChCenterFrequency) == 92);
CHECK(offsetof(WLAN_BSS_ENTRY, ulIeOffset) == 352);
CHECK(offsetof(WLAN_BSS_ENTRY, ulIeSize) == 356);

CHECK(sizeof(WLAN_AVAILABLE_NETWORK) == 628);
CHECK(offsetof(WLAN_AVAILABLE_NETWORK_LIST, Network) == 8);
CHECK(offsetof(WLAN_AVAILABLE_NETWORK, dot11Ssid) == 512);
CHECK(offsetof(WLAN_AVAILABLE_NETWORK, bSecurityEnabled) == 608);
CHECK(offsetof(WLAN_AVAILABLE_NETWORK, dot11DefaultAuthAlgorithm) == 612);

CHECK(sizeof(WLAN_CONNECTION_ATTRIBUTES) == 604);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, dot11Ssid) == 520);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, dot11Bssid) == 560);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, dot11PhyType) == 568);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, wlanSignalQuality) == 576);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, ulRxRate) == 580);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanAssociationAttributes) + offsetof(WLAN_ASSOCIATION_ATTRIBUTES, ulTxRate) == 584);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanSecurityAttributes) + offsetof(WLAN_SECURITY_ATTRIBUTES, bSecurityEnabled) == 588);
CHECK(offsetof(WLAN_CONNECTION_ATTRIBUTES, wlanSecurityAttributes) + offsetof(WLAN_SECURITY_ATTRIBUTES, dot11AuthAlgorithm) == 596);

CHECK(DOT11_AUTH_ALGO_80211_OPEN == 1 && DOT11_AUTH_ALGO_RSNA_PSK == 7 && DOT11_AUTH_ALGO_WPA3_SAE == 9);
CHECK(dot11_phy_type_ht == 7 && dot11_phy_type_vht == 8 && dot11_phy_type_he == 10);
CHECK(wlan_notification_acm_scan_complete == 7 && wlan_notification_acm_scan_fail == 8);
CHECK(WLAN_NOTIFICATION_SOURCE_ACM == 0x8);
CHECK(wlan_intf_opcode_current_connection == 7);

int main(void) { return 0; }
