using Hypostasis.Game;

namespace DeathViewer.Game;

/// <summary>Shared best-effort ASM patch helper - a failed signature scan must never break plugin load.</summary>
internal static class Patches {
    public static AsmPatch? TryPatch(string sig, byte?[] bytes) {
        try {
            var p = new AsmPatch(sig, bytes, true);
            if (!p.IsValid) {
                p.Dispose();
                DvLog.Warn($"asm patch sig not found: {sig}");
                return null;
            }

            DvLog.Debug($"asm patch applied: {sig}");
            return p;
        } catch (Exception e) {
            DvLog.Warn($"asm patch failed for {sig}: {e.Message}");
            return null;
        }
    }

    public static AsmPatch? TryPatch(nint address, byte?[] bytes) {
        try {
            var p = new AsmPatch(address, bytes, true);
            return p.IsValid ? p : null;
        } catch (Exception e) {
            DvLog.Warn($"asm patch failed at 0x{address:X}: {e.Message}");
            return null;
        }
    }
}
