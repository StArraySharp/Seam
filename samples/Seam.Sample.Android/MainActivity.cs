using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace SeamSampleAndroid;

[Activity(Label = "@string/app_name", MainLauncher = true)]
public class MainActivity : Activity
{
    private TextView? _output;
    private Button? _runButton;
    private int _running;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.ParseColor("#0F1419"));
        root.SetPadding(Dp(16), Dp(20), Dp(16), Dp(16));

        var title = new TextView(this)
        {
            Text = "Seam · Android device validation",
            TextSize = 18f
        };
        title.SetTextColor(Color.ParseColor("#7FD1FF"));

        var subtitle = new TextView(this)
        {
            Text = "Managed + native ARM64 detours on this device",
            TextSize = 12f
        };
        subtitle.SetTextColor(Color.ParseColor("#8A97A6"));

        _runButton = new Button(this) { Text = "Run tests again" };
        _runButton.Click += (_, _) => RunTests();

        _output = new TextView(this)
        {
            TextSize = 11.5f,
            Typeface = Typeface.Monospace
        };
        _output.SetTextColor(Color.ParseColor("#D7E0E8"));
        _output.SetTextIsSelectable(true);

        var scroll = new ScrollView(this);
        scroll.AddView(_output, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        root.AddView(title, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(subtitle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(_runButton, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0) { Weight = 1f });

        SetContentView(root);
        RunTests();
    }

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density + 0.5f);

    private void RunTests()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;

        _runButton!.Enabled = false;
        _output!.Text = "Running…";

        var activity = this;
        new Thread(() =>
        {
            string report;
            try
            {
                report = SeamDeviceTests.Run();
            }
            catch (Exception error)
            {
                report = $"Fatal error while running tests:\n{error}";
                Android.Util.Log.Error("SeamDevice", report);
            }

            activity.RunOnUiThread(() =>
            {
                activity._output!.Text = report;
                activity._runButton!.Enabled = true;
                Interlocked.Exchange(ref activity._running, 0);
            });
        })
        {
            IsBackground = true,
            Name = "SeamDeviceTests"
        }.Start();
    }
}
