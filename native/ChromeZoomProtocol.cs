using System.Security.Principal;

namespace DesktopCanvas;

internal static class ChromeZoomProtocol
{
    internal static string PipeName
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return $"DesktopCanvas.ChromeZoom.{identity.User!.Value}";
        }
    }
}
