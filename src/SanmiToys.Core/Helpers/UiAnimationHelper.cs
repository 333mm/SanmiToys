using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WpfPoint = System.Windows.Point;

namespace SanmiToys.Core.Helpers;

/// <summary>
/// アプリ全体で統一されたモダンなマイクロアニメーション（案B: Smooth Spring / iOS・macOS 風）を提供する軽量ヘルパー。
/// すべて GPU 合成プロパティ（Opacity / TranslateTransform / ScaleTransform / RotateTransform）のみを操作し、
/// レイアウト再計算を避けつつ OS の「アニメーションを無効にする」設定を尊重します。
/// </summary>
public static class UiAnimationHelper
{
    private static readonly CubicEase SmoothOutEase = CreateFrozenCubicEase(EasingMode.EaseOut);
    private static readonly BackEase GentleSpringEase = CreateFrozenBackEase(0.32);
    private static readonly BackEase PopSpringEase = CreateFrozenBackEase(0.55);

    /// <summary>
    /// テストまたは設定からアニメーションの有効・無効を上書きできるフラグ。
    /// null の場合は OS の <see cref="SystemParameters.ClientAreaAnimation"/> に従います。
    /// </summary>
    public static bool? ForceAnimationsEnabled { get; set; }

    /// <summary>
    /// 現在マイクロアニメーションが有効かどうかを返します。
    /// </summary>
    public static bool IsAnimationEnabled => ForceAnimationsEnabled ?? SystemParameters.ClientAreaAnimation;

    private static CubicEase CreateFrozenCubicEase(EasingMode mode)
    {
        var ease = new CubicEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    private static BackEase CreateFrozenBackEase(double amplitude)
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };
        ease.Freeze();
        return ease;
    }

    /// <summary>
    /// 要素に再利用可能な (ScaleTransform, RotateTransform, TranslateTransform) の TransformGroup を確保します。
    /// </summary>
    public static (ScaleTransform Scale, RotateTransform Rotate, TranslateTransform Translate) EnsureTransforms(UIElement element, bool centerOrigin = true)
    {
        if (centerOrigin && element.RenderTransformOrigin == new WpfPoint(0, 0))
        {
            element.RenderTransformOrigin = new WpfPoint(0.5, 0.5);
        }

        if (element.RenderTransform is TransformGroup existing
            && existing.Children.Count == 3
            && existing.Children[0] is ScaleTransform s
            && existing.Children[1] is RotateTransform r
            && existing.Children[2] is TranslateTransform t
            && !existing.IsFrozen)
        {
            return (s, r, t);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var rotate = new RotateTransform(0.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(rotate);
        group.Children.Add(translate);
        element.RenderTransform = group;
        return (scale, rotate, translate);
    }

    /// <summary>
    /// スムーズスプリングの入場アニメーション（フェードイン + 下からのスライド + 軽い弾性スケール）。
    /// ポップアップ・フライアウト・ページ遷移・カード入場に共通使用します。
    /// </summary>
    public static void AnimateEntrance(
        UIElement element,
        double offsetY = 12.0,
        double fromScale = 0.94,
        int durationMs = 220,
        int delayMs = 0,
        bool useSpringScale = true)
    {
        var (scale, _, translate) = EnsureTransforms(element);

        if (!IsAnimationEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0.0;
            return;
        }

        var beginTime = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;
        var opacityDuration = TimeSpan.FromMilliseconds(Math.Max(100, (int)(durationMs * 0.8)));
        var motionDuration = TimeSpan.FromMilliseconds(durationMs);

        element.Opacity = 0.0;
        var opacityAnim = new DoubleAnimation(0.0, 1.0, opacityDuration)
        {
            BeginTime = beginTime,
            EasingFunction = SmoothOutEase
        };
        element.BeginAnimation(UIElement.OpacityProperty, opacityAnim);

        if (Math.Abs(offsetY) > 0.01)
        {
            translate.Y = offsetY;
            var slideAnim = new DoubleAnimation(offsetY, 0.0, motionDuration)
            {
                BeginTime = beginTime,
                EasingFunction = SmoothOutEase
            };
            translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        }

        if (Math.Abs(1.0 - fromScale) > 0.001)
        {
            scale.ScaleX = fromScale;
            scale.ScaleY = fromScale;
            IEasingFunction scaleEase = useSpringScale ? GentleSpringEase : SmoothOutEase;
            var sxAnim = new DoubleAnimation(fromScale, 1.0, motionDuration)
            {
                BeginTime = beginTime,
                EasingFunction = scaleEase
            };
            var syAnim = new DoubleAnimation(fromScale, 1.0, motionDuration)
            {
                BeginTime = beginTime,
                EasingFunction = scaleEase
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sxAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, syAnim);
        }
    }

    /// <summary>
    /// 水平・垂直方向のスライド＋フェード遷移（カレンダー月切替・ページ切替向け）。
    /// </summary>
    public static void AnimateSlideFade(UIElement element, double offsetX, double offsetY = 0.0, int durationMs = 190)
    {
        var (_, _, translate) = EnsureTransforms(element);

        if (!IsAnimationEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0.0;
            translate.Y = 0.0;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.25, 1.0, duration) { EasingFunction = SmoothOutEase });

        if (Math.Abs(offsetX) > 0.01)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(offsetX, 0.0, duration) { EasingFunction = SmoothOutEase });
        }

        if (Math.Abs(offsetY) > 0.01)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offsetY, 0.0, duration) { EasingFunction = SmoothOutEase });
        }
    }

    /// <summary>
    /// ボタン操作・コピー完了・トグル ON 時の心地よい弾性ポップ（Scale 0.72 → 1.08 → 1.0）。
    /// </summary>
    public static void AnimatePop(UIElement element, double fromScale = 0.76, int durationMs = 210)
    {
        var (scale, _, _) = EnsureTransforms(element);

        if (!IsAnimationEnabled)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fromScale, 1.0, duration) { EasingFunction = PopSpringEase });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(fromScale, 1.0, duration) { EasingFunction = PopSpringEase });
    }

    /// <summary>
    /// ミュート切替や注意操作時の軽い水平マイクロシェイク＋スケール反応。
    /// </summary>
    public static void AnimateMuteShake(UIElement element, double amplitude = 3.2, int durationMs = 220)
    {
        var (scale, _, translate) = EnsureTransforms(element);

        if (!IsAnimationEnabled)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = 0.0;
            return;
        }

        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(durationMs) };
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(-amplitude, KeyTime.FromPercent(0.22), SmoothOutEase));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(amplitude * 0.85, KeyTime.FromPercent(0.50), SmoothOutEase));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(-amplitude * 0.45, KeyTime.FromPercent(0.76), SmoothOutEase));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), SmoothOutEase));
        translate.BeginAnimation(TranslateTransform.XProperty, shake);

        var pop = new DoubleAnimation(1.14, 1.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = GentleSpringEase };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    /// <summary>
    /// ホバー時の軽やかなスケール＆浮き上がりフィードバック。
    /// </summary>
    public static void AnimateHoverLift(UIElement element, bool isHovered, double liftY = -2.0, double hoverScale = 1.02, int durationMs = 160)
    {
        var (scale, _, translate) = EnsureTransforms(element);
        double targetScale = isHovered ? hoverScale : 1.0;
        double targetY = isHovered ? liftY : 0.0;

        if (!IsAnimationEnabled)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            scale.ScaleX = targetScale;
            scale.ScaleY = targetScale;
            translate.Y = targetY;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        IEasingFunction ease = isHovered ? GentleSpringEase : SmoothOutEase;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, duration) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(targetY, duration) { EasingFunction = SmoothOutEase });
    }

    /// <summary>
    /// ピン留めアイコンなどの滑らかな回転アニメーション。
    /// </summary>
    public static void AnimateRotate(UIElement element, double targetAngle, int durationMs = 200)
    {
        var (_, rotate, _) = EnsureTransforms(element);
        if (!IsAnimationEnabled)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = targetAngle;
            return;
        }

        rotate.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = GentleSpringEase });
    }

    /// <summary>
    /// 音量バーなど RangeBase の値変化を滑らかに補間します。
    /// </summary>
    public static void AnimateRangeValue(RangeBase control, double targetValue, int durationMs = 110)
    {
        if (!IsAnimationEnabled)
        {
            control.BeginAnimation(RangeBase.ValueProperty, null);
            control.Value = targetValue;
            return;
        }

        control.BeginAnimation(
            RangeBase.ValueProperty,
            new DoubleAnimation(targetValue, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = SmoothOutEase },
            HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// 水平オフセットのスライドアニメーション（セグメントピルの移動など）。
    /// </summary>
    public static void AnimateTranslateX(UIElement element, double targetX, int durationMs = 210)
    {
        var (_, _, translate) = EnsureTransforms(element, centerOrigin: false);
        if (!IsAnimationEnabled)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = targetX;
            return;
        }

        translate.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = GentleSpringEase });
    }

    /// <summary>
    /// ポップアップウィンドウの滑らかなフェード＋縮小クローズ。
    /// </summary>
    public static void AnimateFadeOut(UIElement target, int durationMs = 150, double toScale = 0.96, Action? onCompleted = null)
    {
        var (scale, _, _) = EnsureTransforms(target);
        if (!IsAnimationEnabled)
        {
            target.Opacity = 0.0;
            onCompleted?.Invoke();
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        var fadeOut = new DoubleAnimation(0.0, duration) { EasingFunction = SmoothOutEase };
        if (onCompleted != null)
        {
            fadeOut.Completed += (_, _) => onCompleted();
        }
        target.BeginAnimation(UIElement.OpacityProperty, fadeOut);

        if (Math.Abs(1.0 - toScale) > 0.001)
        {
            var sAnim = new DoubleAnimation(toScale, duration) { EasingFunction = SmoothOutEase };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
        }
    }

    /// <summary>
    /// 共有の凍結済み CubicEase Out を返します（FocusDimmer の暗転イージング等で使用）。
    /// </summary>
    public static CubicEase GetCubicEaseOut() => SmoothOutEase;
}
