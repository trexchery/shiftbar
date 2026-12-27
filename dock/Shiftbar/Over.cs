namespace Shiftbar;

/// A window a message box opens over.
internal sealed class Over(IntPtr handle) : System.Windows.Forms.IWin32Window
{
    public IntPtr Handle => handle;
}
