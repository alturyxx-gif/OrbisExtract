using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace OrbisExtract.App.Android
{
    [Application]
    public class Application : AvaloniaAndroidApplication<OrbisExtract.App.App>
    {
        protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
        {
        }

        public override void OnCreate()
        {
            base.OnCreate();
            // Background extraction tasks report their own errors; an unobserved fault must not
            // terminate the process (and with it the foreground service).
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                global::Android.Util.Log.Warn("OrbisExtract", $"Unobserved task exception: {e.Exception.GetBaseException().Message}");
                e.SetObserved();
            };
            AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
                global::Android.Util.Log.Error("OrbisExtract", $"Unhandled exception: {e.Exception}");
        }

        protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        {
            return base.CustomizeAppBuilder(builder)
            .WithInterFont();
        }
    }
}
