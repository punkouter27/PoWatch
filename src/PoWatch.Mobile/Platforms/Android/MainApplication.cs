using Android.App;
using Android.Runtime;

namespace PoWatch.Mobile;

// Debug talks to the local API over plain http://localhost:5000 (adb reverse); Android 9+ blocks
// cleartext by default, which silently hid the dev guest sign-in. Release stays HTTPS-only.
#if DEBUG
[Application(UsesCleartextTraffic = true)]
#else
[Application]
#endif
public class MainApplication(IntPtr handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
