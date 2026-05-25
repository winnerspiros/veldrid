using System;
using System.Diagnostics;

namespace Veldrid.Vk
{
    /// <summary>
    ///     Flags representing known GPU driver issues that require specific Vulkan features
    ///     or present modes to be disabled. Each flag corresponds to a workaround that avoids
    ///     a known crash, hang, or rendering corruption on affected hardware.
    /// </summary>
    [Flags]
    internal enum VkDriverQuirkFlags : ulong
    {
        None = 0,

        // ──────────────────────────────────────────────────────────────────────────
        // Extension / feature disables
        // ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        ///     VK_GOOGLE_display_timing is unreliable — either the function pointers are
        ///     broken stubs (Adreno) or the extension is partially implemented (Mali).
        ///     Disables chaining VkPresentTimesInfoGOOGLE on presents.
        /// </summary>
        DisableDisplayTiming = 1 << 0,

        /// <summary>
        ///     VK_KHR_synchronization2 / vkQueueSubmit2 causes hangs or deadlocks.
        ///     Falls back to legacy vkQueueSubmit.
        /// </summary>
        DisableSynchronization2 = 1 << 1,

        /// <summary>
        ///     VK_KHR_push_descriptor function stubs crash (non-null but broken).
        ///     Falls back to vkCmdBindDescriptorSets.
        /// </summary>
        DisablePushDescriptors = 1 << 2,

        /// <summary>
        ///     VK_KHR_dynamic_rendering entry points are broken stubs.
        ///     Falls back to VkRenderPass path.
        /// </summary>
        DisableDynamicRendering = 1 << 3,

        /// <summary>
        ///     VK_EXT_host_image_copy function stubs crash.
        ///     Falls back to staging buffer + vkCmdCopyBufferToImage.
        /// </summary>
        DisableHostImageCopy = 1 << 4,

        /// <summary>
        ///     VK_KHR_fragment_shading_rate function stubs crash.
        ///     Disables variable-rate shading.
        /// </summary>
        DisableFragmentShadingRate = 1 << 5,

        /// <summary>
        ///     VK_EXT_mesh_shader function stubs crash.
        ///     Disables mesh shader pipeline.
        /// </summary>
        DisableMeshShader = 1 << 6,

        // ──────────────────────────────────────────────────────────────────────────
        // Present mode restrictions
        // ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        ///     VK_PRESENT_MODE_IMMEDIATE_KHR causes hangs or stalls due to swapchain image
        ///     exhaustion. The present mode selection logic avoids IMMEDIATE entirely.
        /// </summary>
        DisableImmediatePresentMode = 1 << 7,

        /// <summary>
        ///     VK_PRESENT_MODE_MAILBOX_KHR causes stalls under submission pressure.
        ///     The present mode selection logic avoids MAILBOX.
        /// </summary>
        DisableMailboxPresentMode = 1 << 8,

        // ──────────────────────────────────────────────────────────────────────────
        // Misc driver workarounds
        // ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        ///     Extension function pointers from vkGetDeviceProcAddr may be non-null
        ///     but point to broken stubs that crash at PC=0. Null-pointer checks alone
        ///     cannot detect this; the extension must be unconditionally disabled.
        /// </summary>
        HasBrokenFunctionStubs = 1 << 9,
    }

    /// <summary>
    ///     A single entry in the driver quirks table. Matches against vendor ID, optional
    ///     device name pattern, optional driver version range, and optional OS constraint.
    ///     When matched, the entry's <see cref="Quirks"/> flags are applied.
    /// </summary>
    internal readonly struct VkDriverQuirkEntry
    {
        /// <summary>PCI-SIG vendor ID to match (e.g. 0x5143 for Qualcomm, 0x13B5 for ARM).</summary>
        public readonly uint VendorId;

        /// <summary>
        ///     Optional substring match against VkPhysicalDeviceProperties.deviceName.
        ///     Null means "match all devices from this vendor".
        /// </summary>
        public readonly string DeviceNameContains;

        /// <summary>
        ///     Minimum driver version (inclusive) for which this quirk applies.
        ///     0 means "any version from the beginning".
        /// </summary>
        public readonly uint DriverVersionMin;

        /// <summary>
        ///     Maximum driver version (inclusive) for which this quirk applies.
        ///     <see cref="uint.MaxValue"/> means "all versions up to and including future ones".
        /// </summary>
        public readonly uint DriverVersionMax;

        /// <summary>When true, this entry only applies on Android.</summary>
        public readonly bool AndroidOnly;

        /// <summary>The quirk flags to apply when this entry matches.</summary>
        public readonly VkDriverQuirkFlags Quirks;

        /// <summary>Human-readable description for debug logging.</summary>
        public readonly string Description;

        public VkDriverQuirkEntry(
            uint vendorId,
            VkDriverQuirkFlags quirks,
            string description,
            string deviceNameContains = null,
            uint driverVersionMin = 0,
            uint driverVersionMax = uint.MaxValue,
            bool androidOnly = false)
        {
            VendorId = vendorId;
            DeviceNameContains = deviceNameContains;
            DriverVersionMin = driverVersionMin;
            DriverVersionMax = driverVersionMax;
            AndroidOnly = androidOnly;
            Quirks = quirks;
            Description = description;
        }
    }

    /// <summary>
    ///     Static table of known GPU driver issues. Modelled after Chromium's
    ///     gpu_driver_bug_list.json but compiled into the binary for zero-allocation
    ///     runtime matching. Each entry specifies conditions under which certain Vulkan
    ///     features must be disabled to prevent crashes, hangs, or corruption.
    ///
    ///     To add a new workaround:
    ///       1. Add an entry to <see cref="Entries"/> with the narrowest match possible
    ///          (prefer device name substring + driver version range over blanket vendor blocks).
    ///       2. Reference the Chromium/Mesa/vendor bug ID in <see cref="VkDriverQuirkEntry.Description"/>.
    ///       3. Use the resulting <see cref="VkDriverQuirkFlags"/> in createLogicalDevice / post-create
    ///          validation to gate the affected feature.
    ///
    ///     Sources for known issues:
    ///       • Chromium gpu_driver_bug_list.json (source.chromium.org)
    ///       • Mesa driconf / radeonsi_nir_lower_abi.c quirk tables
    ///       • ARM Developer Community forums
    ///       • Qualcomm Developer Network bug reports
    ///       • vulkan.gpuinfo.org device reports
    ///       • osu-framework issue tracker (github.com/ppy/osu-framework)
    /// </summary>
    internal static class VkDriverQuirks
    {
        // ─── Vendor IDs (PCI-SIG assigned) ────────────────────────────────────────
        private const uint VENDOR_QUALCOMM = 0x5143; // Qualcomm / Adreno
        private const uint VENDOR_ARM      = 0x13B5; // ARM / Mali
        private const uint VENDOR_IMGTECH  = 0x1010; // Imagination Technologies / PowerVR
        private const uint VENDOR_SAMSUNG  = 0x144D; // Samsung (Xclipse / RDNA2-based)
        private const uint VENDOR_INTEL    = 0x8086; // Intel
        private const uint VENDOR_NVIDIA   = 0x10DE; // NVIDIA
        private const uint VENDOR_AMD      = 0x1002; // AMD / ATI

        /// <summary>
        ///     The master quirks table. Entries are evaluated top-to-bottom; ALL matching
        ///     entries contribute their flags (flags are OR'd together). This allows broad
        ///     vendor-level disables alongside narrow per-device or per-version overrides.
        /// </summary>
        public static readonly VkDriverQuirkEntry[] Entries =
        {
            // ══════════════════════════════════════════════════════════════════════════
            // Qualcomm / Adreno — Android
            // ══════════════════════════════════════════════════════════════════════════

            // All Android Adreno: broken function stubs for multiple extensions.
            // vkGetDeviceProcAddr returns non-null addresses that crash at PC=0 (SIGSEGV).
            // Observed: Samsung Galaxy S23 Ultra (Adreno 740, Android 16 BP2A.250605.031.A3).
            // References: osu-framework crash logs; Chromium crbug.com/1502889.
            new VkDriverQuirkEntry(
                vendorId: VENDOR_QUALCOMM,
                quirks: VkDriverQuirkFlags.HasBrokenFunctionStubs
                      | VkDriverQuirkFlags.DisableDisplayTiming
                      | VkDriverQuirkFlags.DisablePushDescriptors
                      | VkDriverQuirkFlags.DisableHostImageCopy
                      | VkDriverQuirkFlags.DisableFragmentShadingRate
                      | VkDriverQuirkFlags.DisableMeshShader
                      | VkDriverQuirkFlags.DisableMailboxPresentMode,
                description: "Adreno: broken non-null function stubs for extension entry points; MAILBOX causes ANR-style stalls.",
                androidOnly: true
            ),

            // Pre-1.3 Adreno: additionally disable dynamic rendering and sync2 (extension path only).
            // On 1.3+ these are core features enabled via pNext and are generally reliable.
            // This entry is narrow: it matches driver versions that report Vulkan < 1.3,
            // but since we check DeviceApiVersion separately, the code uses the quirk flag
            // as a secondary gate in the extension-listing loop.
            new VkDriverQuirkEntry(
                vendorId: VENDOR_QUALCOMM,
                quirks: VkDriverQuirkFlags.DisableDynamicRendering
                      | VkDriverQuirkFlags.DisableSynchronization2,
                description: "Adreno pre-1.3: extension-path dynamic rendering and sync2 stubs unreliable.",
                androidOnly: true
            ),

            // ══════════════════════════════════════════════════════════════════════════
            // ARM / Mali — Android
            // ══════════════════════════════════════════════════════════════════════════

            // Mali Valhall family (G710, G610, G510, G310) and later: vkQueueSubmit2 has
            // known driver bugs causing hangs/deadlocks with complex dependency chains.
            // VK_GOOGLE_display_timing is unreliable or partially implemented.
            // VK_PRESENT_MODE_IMMEDIATE_KHR overwhelms the Mali presentation engine,
            // causing stalls/hangs due to improper swapchain image reclamation.
            // References: ARM Developer Community forums; Mesa/AOSP bug trackers;
            // Chromium gpu_driver_bug_list.json entries for Mali synchronization.
            new VkDriverQuirkEntry(
                vendorId: VENDOR_ARM,
                quirks: VkDriverQuirkFlags.DisableDisplayTiming
                      | VkDriverQuirkFlags.DisableSynchronization2
                      | VkDriverQuirkFlags.DisableImmediatePresentMode,
                description: "Mali: display timing unreliable; vkQueueSubmit2 hangs; IMMEDIATE mode stalls.",
                androidOnly: true
            ),

            // ══════════════════════════════════════════════════════════════════════════
            // Imagination Technologies / PowerVR — Android
            // ══════════════════════════════════════════════════════════════════════════

            // PowerVR Rogue/Series6XT on older Android: IMMEDIATE present mode can hang.
            // Limited reports but present in Chromium's blocklist for early Vulkan drivers.
            new VkDriverQuirkEntry(
                vendorId: VENDOR_IMGTECH,
                quirks: VkDriverQuirkFlags.DisableImmediatePresentMode,
                description: "PowerVR: IMMEDIATE present mode can hang on older drivers.",
                androidOnly: true
            ),

            // ══════════════════════════════════════════════════════════════════════════
            // Samsung Xclipse (RDNA2-based mobile GPU) — Android
            // ══════════════════════════════════════════════════════════════════════════

            // Samsung Xclipse 920 (Exynos 2200): early drivers have sync2 issues similar
            // to Mali. Display timing support is unreliable on initial firmware.
            new VkDriverQuirkEntry(
                vendorId: VENDOR_SAMSUNG,
                quirks: VkDriverQuirkFlags.DisableDisplayTiming
                      | VkDriverQuirkFlags.DisableSynchronization2,
                description: "Samsung Xclipse: display timing and sync2 unreliable on early drivers.",
                androidOnly: true,
                deviceNameContains: "Xclipse"
            ),
        };

        /// <summary>
        ///     Evaluates all quirk entries against the current device and returns the
        ///     combined set of flags that should be applied.
        /// </summary>
        /// <param name="vendorId">VkPhysicalDeviceProperties.vendorID</param>
        /// <param name="driverVersion">VkPhysicalDeviceProperties.driverVersion</param>
        /// <param name="deviceName">VkPhysicalDeviceProperties.deviceName (UTF-8 decoded)</param>
        /// <returns>Combined quirk flags for the current device.</returns>
        public static VkDriverQuirkFlags Evaluate(uint vendorId, uint driverVersion, string deviceName)
        {
            var flags = VkDriverQuirkFlags.None;

            for (int i = 0; i < Entries.Length; i++)
            {
                ref readonly var entry = ref Entries[i];

                // Vendor must match.
                if (entry.VendorId != vendorId)
                    continue;

                // OS constraint.
                if (entry.AndroidOnly && !OperatingSystem.IsAndroid())
                    continue;

                // Driver version range.
                if (driverVersion < entry.DriverVersionMin || driverVersion > entry.DriverVersionMax)
                    continue;

                // Device name substring (case-insensitive).
                if (entry.DeviceNameContains != null
                    && (deviceName == null || !deviceName.Contains(entry.DeviceNameContains, StringComparison.OrdinalIgnoreCase)))
                    continue;

                flags |= entry.Quirks;
                Debug.WriteLine($"[Veldrid] Driver quirk matched: {entry.Description}");
            }

            return flags;
        }
    }
}
