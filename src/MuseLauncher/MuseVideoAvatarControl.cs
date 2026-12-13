using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MuseLauncher;

/// <summary>
/// 与 muse.ai 官方 Hatch 头像一致的 WPF 双槽交叉淡入淡出视频头像控件：
/// - 底层垫静态兜底图（首帧解码前零黑屏）；
/// - 上层双 MediaElement 槽位：切状态（idle -> working -> making_something）时旧视频继续播放不中断，
///   新视频在备用槽位加载并按页面同款 500ms 交叉淡入，淡入完成后再停止旧槽位；
/// - 静音循环播放、圆角裁切、卸载自动释放。
/// </summary>
public sealed class MuseVideoAvatarControl : Grid
{
    private readonly Image fallbackImage;
    private readonly MediaElement slotA;
    private readonly MediaElement slotB;
    private MediaElement activeSlot;
    private MediaElement? pendingSlot;
    private string currentVideoPath;
    private int pendingStartPosMs;
    private int pendingTransitionMs = 500;
    private bool activeHasOpened;

    public MuseVideoAvatarControl(double size, string videoPath, BitmapSource? fallbackBitmap)
    {
        currentVideoPath = videoPath;
        Width = size;
        Height = size;
        var radius = size * 0.28;
        Clip = new RectangleGeometry(new Rect(0, 0, size, size), radius, radius);
        Background = Brushes.White;

        fallbackImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Source = fallbackBitmap,
        };
        RenderOptions.SetBitmapScalingMode(fallbackImage, BitmapScalingMode.HighQuality);
        Children.Add(fallbackImage);

        slotA = CreateMediaSlot();
        slotB = CreateMediaSlot();
        Children.Add(slotA);
        Children.Add(slotB);

        activeSlot = slotA;
        Loaded += (_, _) => StartSlot(activeSlot, currentVideoPath, 0, 220, isPending: false);
        Unloaded += (_, _) =>
        {
            StopSlot(slotA);
            StopSlot(slotB);
            pendingSlot = null;
        };
    }

    public void SwitchVideo(string newVideoPath, BitmapSource? newFallback, int startPosMs, int transitionMs)
    {
        if (newFallback != null)
        {
            fallbackImage.Source = newFallback;
        }
        if (string.IsNullOrWhiteSpace(newVideoPath) || !File.Exists(newVideoPath)) return;
        if (string.Equals(newVideoPath, currentVideoPath, StringComparison.OrdinalIgnoreCase) && activeHasOpened)
            return;

        currentVideoPath = newVideoPath;
        var dur = transitionMs > 0 ? Math.Min(transitionMs, 1500) : 500;

        if (!activeHasOpened)
        {
            pendingSlot = null;
            StartSlot(activeSlot, newVideoPath, startPosMs, dur, isPending: false);
            return;
        }

        var incoming = ReferenceEquals(activeSlot, slotA) ? slotB : slotA;
        if (pendingSlot != null && !ReferenceEquals(pendingSlot, activeSlot) && !ReferenceEquals(pendingSlot, incoming))
        {
            StopSlot(pendingSlot);
        }
        pendingSlot = incoming;
        Panel.SetZIndex(activeSlot, 1);
        Panel.SetZIndex(incoming, 2);
        incoming.BeginAnimation(OpacityProperty, null);
        incoming.Opacity = 0;
        StartSlot(incoming, newVideoPath, startPosMs, dur, isPending: true);
    }

    private MediaElement CreateMediaSlot()
    {
        var me = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            Stretch = Stretch.UniformToFill,
            IsMuted = true,
            Volume = 0,
            ScrubbingEnabled = true,
            Opacity = 0,
        };
        me.MediaOpened += (_, _) => OnSlotMediaOpened(me);
        me.MediaEnded += (_, _) =>
        {
            try
            {
                me.Position = TimeSpan.Zero;
                me.Play();
            }
            catch { }
        };
        me.MediaFailed += (_, _) =>
        {
            me.BeginAnimation(OpacityProperty, null);
            me.Opacity = 0;
            StopSlot(me);
        };
        return me;
    }

    private void StartSlot(MediaElement slot, string path, int startPosMs, int transitionMs, bool isPending)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        pendingStartPosMs = Math.Max(0, startPosMs);
        pendingTransitionMs = transitionMs > 0 ? transitionMs : 500;
        if (!isPending) activeHasOpened = false;
        try
        {
            slot.Stop();
            slot.Source = new Uri(path, UriKind.Absolute);
            slot.Play();
        }
        catch
        {
            slot.Opacity = 0;
        }
    }

    private void OnSlotMediaOpened(MediaElement slot)
    {
        try
        {
            if (pendingStartPosMs > 50 && slot.NaturalDuration.HasTimeSpan)
            {
                var durMs = (int)slot.NaturalDuration.TimeSpan.TotalMilliseconds;
                if (durMs > 300)
                {
                    slot.Position = TimeSpan.FromMilliseconds(pendingStartPosMs % durMs);
                }
            }
        }
        catch { }

        if (ReferenceEquals(slot, activeSlot))
        {
            activeHasOpened = true;
            var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(Math.Min(pendingTransitionMs, 260)));
            slot.BeginAnimation(OpacityProperty, anim);
            return;
        }

        if (!ReferenceEquals(slot, pendingSlot))
        {
            StopSlot(slot);
            return;
        }

        var outgoing = activeSlot;
        activeSlot = slot;
        pendingSlot = null;
        activeHasOpened = true;

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(pendingTransitionMs));
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(outgoing, activeSlot))
            {
                outgoing.BeginAnimation(OpacityProperty, null);
                outgoing.Opacity = 0;
                StopSlot(outgoing);
            }
        };
        slot.BeginAnimation(OpacityProperty, fade);
    }

    private static void StopSlot(MediaElement slot)
    {
        try
        {
            slot.Stop();
            slot.Close();
            slot.Source = null;
        }
        catch { }
    }
}
