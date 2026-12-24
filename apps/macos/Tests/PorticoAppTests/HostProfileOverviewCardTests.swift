import XCTest
@testable import PorticoApp

final class HostProfileOverviewCardTests: XCTestCase {
    func testParsesServiceChipNameAndDetailCleanly() {
        let withParen = DossierServiceChipItem.parse("caddy-mt6000 (:18080 / :18443 reverse proxy)")
        XCTAssertEqual(withParen.name, "caddy-mt6000")
        XCTAssertEqual(withParen.detail, ":18080 / :18443 reverse proxy")

        let withChineseParen = DossierServiceChipItem.parse("dnsmasq（:53 本地解析）")
        XCTAssertEqual(withChineseParen.name, "dnsmasq")
        XCTAssertEqual(withChineseParen.detail, ":53 本地解析")

        let truncatedTail = DossierServiceChipItem.parse("easytier (cobotact-internal, 10.126.126.1/24…")
        XCTAssertEqual(truncatedTail.name, "easytier")
        XCTAssertEqual(truncatedTail.detail, "cobotact-internal, 10.126.126.1/24…")

        let plain = DossierServiceChipItem.parse("nginx")
        XCTAssertEqual(plain.name, "nginx")
        XCTAssertNil(plain.detail)
    }

    func testMetricsCapsCollapsedServicesAndCautionsAndExposesExpandableDetails() {
        let profile = HostProfile(
            purpose: "Office GL-MT6000 router & reverse-proxy gateway",
            architecture: "aarch64 OpenWrt 24.10.4",
            key_services: [
                "easytier (10.126.126.1)",
                "caddy-mt6000 (:18443)",
                "mt6000-edge (:80/:443)",
                "nginx (:80)",
                "uhttpd (:8080)",
                "dnsmasq (:53)",
                "dropbear (:22)",
                "chronyd (:123)",
            ],
            notes: "Kernel includes kmod-nft-tproxy.",
            cautions: [
                "1GiB RAM edge device",
                "Same LAN IP as home mt6000",
                "Local patch in /usr/sbin/gl-ngx-session",
                "No Clash/Mihomo installed",
            ]
        )

        let collapsed = HostProfileCardMetrics.build(for: profile, expanded: false)
        XCTAssertEqual(collapsed.visibleServices.count, HostProfileCardMetrics.collapsedServiceLimit)
        XCTAssertEqual(collapsed.hiddenServiceCount, 2)
        XCTAssertEqual(collapsed.visibleCautions.count, HostProfileCardMetrics.collapsedCautionLimit)
        XCTAssertEqual(collapsed.hiddenCautionCount, 2)
        XCTAssertTrue(collapsed.hasArchitecture)
        XCTAssertTrue(collapsed.hasNotes)
        XCTAssertTrue(collapsed.hasExpandableDetails)

        let expanded = HostProfileCardMetrics.build(for: profile, expanded: true)
        XCTAssertEqual(expanded.visibleServices.count, 8)
        XCTAssertEqual(expanded.hiddenServiceCount, 0)
        XCTAssertEqual(expanded.visibleCautions.count, 4)
        XCTAssertEqual(expanded.hiddenCautionCount, 0)
        XCTAssertTrue(expanded.hasExpandableDetails)
    }

    func testMinimalProfileHasNoUnnecessaryExpandButton() {
        let minimal = HostProfile(
            purpose: "Dev Linux box",
            key_services: ["docker", "nginx (:443)"],
            cautions: ["Avoid rm -rf /srv"]
        )
        let metrics = HostProfileCardMetrics.build(for: minimal, expanded: false)
        XCTAssertFalse(metrics.hasExpandableDetails)
        XCTAssertEqual(metrics.visibleServices.count, 2)
        XCTAssertEqual(metrics.visibleCautions.count, 1)
    }
}
