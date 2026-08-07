using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GoingDark.UI;

/// <summary>Small styled yes/no (or acknowledge) dialog, so the app never shows a stock MessageBox.</summary>
public static class ConfirmDialog
{
    public static bool Show(Window owner, string title, string message, string okText, string? cancelText)
    {
        var window = new Window
        {
            Title = title,
            Owner = owner,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)Application.Current.Resources["BgBrush"],
            ShowInTaskbar = false
        };

        var root = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["AccentDimBrush"],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18)
        };

        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = title.ToUpperInvariant(),
            Style = (Style)Application.Current.Resources["BaseText"],
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)Application.Current.Resources["AccentBrush"],
            Margin = new Thickness(0, 0, 0, 12)
        });

        stack.Children.Add(new TextBlock
        {
            Text = message,
            Style = (Style)Application.Current.Resources["BaseText"],
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextDimBrush"],
            Margin = new Thickness(0, 0, 0, 18)
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var result = false;

        if (cancelText is not null)
        {
            var cancel = new Button
            {
                Content = cancelText,
                Style = (Style)Application.Current.Resources["FlatButton"],
                Width = 110,
                Margin = new Thickness(0, 0, 8, 0)
            };
            cancel.Click += (_, _) => { result = false; window.Close(); };
            buttons.Children.Add(cancel);
        }

        var ok = new Button
        {
            Content = okText,
            Style = (Style)Application.Current.Resources["FlatButton"],
            Width = 110,
            IsDefault = true
        };
        ok.Click += (_, _) => { result = true; window.Close(); };
        buttons.Children.Add(ok);

        stack.Children.Add(buttons);
        root.Child = stack;
        window.Content = root;
        window.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) window.Close(); };
        window.ShowDialog();
        return result;
    }
}

/// <summary>
/// Optional confirmation blip, synthesised so the executable stays a single file.
/// Off by default; only played when the user enables sound effects.
/// </summary>
public static class SoundFx
{
    public static void PlayConfirmation(bool success)
    {
        try
        {
            var wav = success
                ? BuildTone([(880, 60), (0, 20), (1320, 90)])
                : BuildTone([(440, 90), (0, 20), (330, 120)]);

            using var stream = new MemoryStream(wav);
            using var player = new SoundPlayer(stream);
            player.Play();
        }
        catch
        {
            // Sound is a nicety; never let it break an operation.
        }
    }

    private static byte[] BuildTone(IReadOnlyList<(int Frequency, int Milliseconds)> segments)
    {
        const int sampleRate = 22050;
        const short amplitude = 5000;

        var totalSamples = segments.Sum(s => sampleRate * s.Milliseconds / 1000);
        var data = new byte[totalSamples * 2];
        var index = 0;

        foreach (var (frequency, milliseconds) in segments)
        {
            var count = sampleRate * milliseconds / 1000;
            for (var i = 0; i < count; i++)
            {
                short sample = 0;
                if (frequency > 0)
                {
                    // Short attack/decay envelope keeps it from clicking.
                    var envelope = Math.Min(1.0, Math.Min(i, count - i) / (sampleRate * 0.012));
                    sample = (short)(amplitude * envelope *
                                     Math.Sin(2 * Math.PI * frequency * i / sampleRate));
                }
                data[index++] = (byte)(sample & 0xFF);
                data[index++] = (byte)((sample >> 8) & 0xFF);
            }
        }

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + data.Length);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);            // PCM
        w.Write((short)1);            // mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);      // byte rate
        w.Write((short)2);            // block align
        w.Write((short)16);           // bits per sample
        w.Write("data"u8.ToArray());
        w.Write(data.Length);
        w.Write(data);
        w.Flush();
        return ms.ToArray();
    }
}
