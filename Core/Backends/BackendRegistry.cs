using GoingDark.Core.Abstractions;
using GoingDark.Core.Backends.Corsair;
using GoingDark.Core.Backends.Logitech;
using GoingDark.Core.Backends.OpenRgb;
using GoingDark.Core.Backends.Razer;
using GoingDark.Core.Backends.Vendor;
using GoingDark.Core.Hardware;
using GoingDark.Core.Settings;

namespace GoingDark.Core.Backends;

/// <summary>
/// Builds the backend set. Ordering is by <see cref="IRgbBackend.Priority"/>: OpenRGB first,
/// then vendor SDKs that are actually drivable, then detection-only entries.
/// </summary>
public static class BackendRegistry
{
    private static VendorSoftwareSpec Spec(string id) =>
        VendorSoftwareDetector.KnownSoftware.First(s => s.Id == id);

    public static IReadOnlyList<IRgbBackend> CreateAll(AppSettings settings)
    {
        var backends = new List<IRgbBackend>
        {
            new OpenRgbBackend(settings.OpenRgbHost, settings.OpenRgbPort),
            new RazerChromaBackend(),
            new CorsairICueBackend(),
            new LogitechBackend(),

            new VendorDetectionBackend(Spec("asus"), "ASUS AURA", 200,
                "ASUS provides no redistributable local control interface - use OpenRGB for ASUS lighting"),
            new VendorDetectionBackend(Spec("msi"), "MSI MYSTIC LIGHT", 210,
                "the Mystic Light SDK requires a vendor-signed application - use OpenRGB for MSI lighting"),
            new VendorDetectionBackend(Spec("gigabyte"), "GIGABYTE RGB FUSION", 220,
                "no documented local control interface - use OpenRGB for Gigabyte lighting"),
            new VendorDetectionBackend(Spec("asrock"), "ASROCK POLYCHROME", 230,
                "no documented local control interface - use OpenRGB for ASRock lighting"),
            new VendorDetectionBackend(Spec("steelseries"), "STEELSERIES GG", 240,
                "GameSense only drives event-bound effects, not a lighting off switch - use OpenRGB"),
            new VendorDetectionBackend(Spec("nzxt"), "NZXT CAM", 250,
                "NZXT publishes no local control API - use OpenRGB for NZXT lighting")
        };

        return backends.OrderBy(b => b.Priority).ToList();
    }
}
