using System.Runtime.InteropServices;

namespace CloudDisk.Core;

public static partial class PowerState
{
    /// <summary>Repousse la mise en veille automatique, comme un mouvement de souris. À répéter tant qu'un transfert est en cours.</summary>
    public static void StayAwake()
    {
        const uint systemRequired = 1;
        SetThreadExecutionState(systemRequired);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}