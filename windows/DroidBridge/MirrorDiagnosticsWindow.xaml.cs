using System.Windows;

namespace DroidBridge.App;

public partial class MirrorDiagnosticsWindow : Window
{
    internal MirrorDiagnosticsWindow()
    {
        InitializeComponent();
    }

    internal void Update(
        string status,
        string profile,
        string videoRate,
        string controlRate,
        string frames,
        string videoSize,
        string viewport,
        string pixelStatus,
        IReadOnlyList<string> events)
    {
        SessionText.Text = status;
        ProfileText.Text = profile;
        VideoRateText.Text = videoRate;
        ControlRateText.Text = controlRate;
        FramesText.Text = frames;
        VideoSizeText.Text = videoSize;
        ViewportText.Text = viewport;
        PixelStatusText.Text = pixelStatus;
        if (EventsList.ItemsSource is IReadOnlyList<string> previous && previous.SequenceEqual(events))
        {
            return;
        }

        EventsList.ItemsSource = events;
        if (events.Count > 0)
        {
            EventsList.ScrollIntoView(events[^1]);
        }
    }
}
