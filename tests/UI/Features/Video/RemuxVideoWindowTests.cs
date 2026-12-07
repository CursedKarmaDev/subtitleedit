using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Nikse.SubtitleEdit.Features.Video.RemuxVideo;
using Nikse.SubtitleEdit.Logic;
using Nikse.SubtitleEdit.Logic.Config;
using Nikse.SubtitleEdit.Logic.Media;

namespace UITests.Features.Video;

public class RemuxVideoWindowTests
{
    private sealed class NullServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [AvaloniaFact]
    public void PreviewPosition_TypedSecondsAndRejectedInputKeepSliderBinding()
    {
        using var settings = new SettingsScope("General.RememberPositionAndSize");
        Se.Settings.General.RememberPositionAndSize = false;

        // No video is initialized: changing the position must not launch FFmpeg or dialogs.
        var vm = new RemuxVideoViewModel(
            new FileHelper(),
            new FolderHelper(),
            new WindowService(new NullServiceProvider()))
        {
            StylePreviewDurationSeconds = 600,
            StylePreviewPositionSeconds = 0,
        };
        var window = new RemuxVideoWindow(vm);
        try
        {
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            var input = window.GetLogicalDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == "Preview position");
            var slider = window.GetLogicalDescendants().OfType<Slider>().Single();

            void TypeAndCommit(string value)
            {
                Assert.True(input.Focus());
                input.SelectAll();
                window.KeyTextInput(value);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.IsVisible);
            }

            TypeAndCommit("70");
            Assert.Equal(70, vm.StylePreviewPositionSeconds);
            Assert.Equal(70, slider.Value);
            Assert.Equal("0:01:10", input.Text);

            slider.SetCurrentValue(Slider.ValueProperty, 95d);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(95, vm.StylePreviewPositionSeconds);
            Assert.Equal("0:01:35", input.Text);

            TypeAndCommit("invalid");
            Assert.Equal(95, vm.StylePreviewPositionSeconds);
            Assert.Equal(95, slider.Value);
            Assert.Equal("0:01:35", input.Text);

            slider.SetCurrentValue(Slider.ValueProperty, 22d);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(22, vm.StylePreviewPositionSeconds);
            Assert.Equal("0:00:22", input.Text);
        }
        finally
        {
            window.Close();
        }
    }
}
