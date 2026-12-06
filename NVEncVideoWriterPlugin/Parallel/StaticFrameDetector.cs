using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace NVEncVideoWriterPlugin.Parallel;

internal sealed class StaticFrameDetector
{
    private static readonly HashSet<string> DeterministicStandardEffects = new(StringComparer.Ordinal)
    {
        "YukkuriMovieMaker.Project.Effects.ArcBendEffect",
        "YukkuriMovieMaker.Project.Effects.BorderBlurEffect",
        "YukkuriMovieMaker.Project.Effects.CenterPointEffect",
        "YukkuriMovieMaker.Project.Effects.ChromaKeyEffect",
        "YukkuriMovieMaker.Project.Effects.ChromaKeyEffect2",
        "YukkuriMovieMaker.Project.Effects.ChromaticAberrationEffect",
        "YukkuriMovieMaker.Project.Effects.CircularDuplicatorEffect",
        "YukkuriMovieMaker.Project.Effects.CopyAndReverseEffect",
        "YukkuriMovieMaker.Project.Effects.CropByAngleEffect",
        "YukkuriMovieMaker.Project.Effects.CropEffect",
        "YukkuriMovieMaker.Project.Effects.DiffusionLightEffect",
        "YukkuriMovieMaker.Project.Effects.DirectionalBlurEffect",
        "YukkuriMovieMaker.Project.Effects.DrawPositionEffect",
        "YukkuriMovieMaker.Project.Effects.ExposureEffect",
        "YukkuriMovieMaker.Project.Effects.FillBackgroundEffect",
        "YukkuriMovieMaker.Project.Effects.FillForegroundEffect",
        "YukkuriMovieMaker.Project.Effects.FrameLineEffect",
        "YukkuriMovieMaker.Project.Effects.GammaCorrectionEffect",
        "YukkuriMovieMaker.Project.Effects.GaussianBlurEffect",
        "YukkuriMovieMaker.Project.Effects.GradientEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneBorderBlurEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneOutlineEffect",
        "YukkuriMovieMaker.Project.Effects.HalfToneShadowEffect",
        "YukkuriMovieMaker.Project.Effects.HightlightsAndShadowsEffect",
        "YukkuriMovieMaker.Project.Effects.InnerHalfToneShadowEffect",
        "YukkuriMovieMaker.Project.Effects.InnerShadowEffect",
        "YukkuriMovieMaker.Project.Effects.InvertEffect",
        "YukkuriMovieMaker.Project.Effects.LinearTransferEffect",
        "YukkuriMovieMaker.Project.Effects.MarginEffect",
        "YukkuriMovieMaker.Project.Effects.MonocolorizationEffect",
        "YukkuriMovieMaker.Project.Effects.MorphologyEffect",
        "YukkuriMovieMaker.Project.Effects.MosaicEffect",
        "YukkuriMovieMaker.Project.Effects.NoiseReductionEffect",
        "YukkuriMovieMaker.Project.Effects.OpacityEffect",
        "YukkuriMovieMaker.Project.Effects.OutlineEffect",
        "YukkuriMovieMaker.Project.Effects.PolarDrawPositionEffect",
        "YukkuriMovieMaker.Project.Effects.PolarTransformEffect",
        "YukkuriMovieMaker.Project.Effects.PosterizeEffect",
        "YukkuriMovieMaker.Project.Effects.RadialBlurEffect",
        "YukkuriMovieMaker.Project.Effects.RadialLightEffect",
        "YukkuriMovieMaker.Project.Effects.RotateEffect",
        "YukkuriMovieMaker.Project.Effects.RoundCornerEffect",
        "YukkuriMovieMaker.Project.Effects.SepiaEffect",
        "YukkuriMovieMaker.Project.Effects.ShadowEffect",
        "YukkuriMovieMaker.Project.Effects.SharpenEffect",
        "YukkuriMovieMaker.Project.Effects.SkewEffect",
        "YukkuriMovieMaker.Project.Effects.TilingEffect",
        "YukkuriMovieMaker.Project.Effects.TintEffect",
        "YukkuriMovieMaker.Project.Effects.XYToPolarTransformEffect",
        "YukkuriMovieMaker.Project.Effects.ZoomEffect"
    };

    private readonly int _fps;
    private readonly List<IVideoItem> _visibleVideoItems = [];
    private readonly List<IItem> _visibleFaceItems = [];

    public StaticFrameDetector(Scene scene)
    {
        var timeline = scene.Timeline;
        _fps = Math.Max(1, scene.FPS);
        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || (item.Layer >= 0 && !timeline.LayerSettings.IsVisibles[item.Layer]))
            {
                continue;
            }

            if (item is IVideoItem videoItem)
            {
                _visibleVideoItems.Add(videoItem);
            }

            if (item is TachieFaceItem or VoiceItem)
            {
                _visibleFaceItems.Add(item);
            }
        }
    }

    public bool CanSkipFrame(int frame, ITimelineSource? renderedSource)
    {
        if (frame <= 0)
        {
            return false;
        }

        var prevFrame = frame - 1;
        foreach (var faceItem in _visibleFaceItems)
        {
            var prevActive = IsActiveAt(faceItem, prevFrame);
            var currActive = IsActiveAt(faceItem, frame);
            if (prevActive != currActive)
            {
                return false;
            }

            if (currActive && !IsFaceItemStaticBetween(faceItem, prevFrame, frame))
            {
                return false;
            }
        }

        Dictionary<IVideoItem, ISource>? itemSources = null;
        foreach (var item in _visibleVideoItems)
        {
            var prevActive = IsActiveAt(item, prevFrame);
            var currActive = IsActiveAt(item, frame);
            if (prevActive != currActive)
            {
                return false;
            }

            if (!currActive)
            {
                continue;
            }

            if (!IsStaticItemBetween(item, prevFrame, frame, renderedSource, ref itemSources))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsStaticItemBetween(
        IVideoItem item,
        int prevFrame,
        int currFrame,
        ITimelineSource? renderedSource,
        ref Dictionary<IVideoItem, ISource>? itemSources)
    {
        var itemLength = Math.Max(1, item.Length);
        var prevItemFrame = Math.Max(0, prevFrame - item.Frame);
        var currItemFrame = Math.Max(0, currFrame - item.Frame);

        if (!IsItemTypeStaticBetween(item, prevItemFrame, currItemFrame, itemLength, renderedSource, ref itemSources))
        {
            return false;
        }

        if (!IsFadeStatic(item.FadeIn, item.FadeOut, prevItemFrame, currItemFrame, itemLength, _fps))
        {
            return false;
        }

        if (!IsAnimationEqual(item.X, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Y, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Z, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Opacity, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Zoom, prevItemFrame, currItemFrame, itemLength, _fps)
            || !IsAnimationEqual(item.Rotation, prevItemFrame, currItemFrame, itemLength, _fps))
        {
            return false;
        }

        foreach (var effect in item.VideoEffects)
        {
            if (!effect.IsEnabled)
            {
                continue;
            }

            if (!IsDeterministicEffect(effect))
            {
                return false;
            }

            if (effect is Animatable animatable && !AreAnimatablesEqual(animatable, prevItemFrame, currItemFrame, itemLength, _fps))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsItemTypeStaticBetween(
        IVideoItem item,
        int prevItemFrame,
        int currItemFrame,
        int itemLength,
        ITimelineSource? renderedSource,
        ref Dictionary<IVideoItem, ISource>? itemSources)
    {
        switch (item)
        {
            case ImageItem:
                return true;

            case TextItem text:
                if (text.DisplayInterval > 0 || text.HideInterval > 0 || HasControlTag(text.Text))
                {
                    return false;
                }

                return IsAnimationEqual(text.FontSize, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.LineHeight2, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.LetterSpacing2, prevItemFrame, currItemFrame, itemLength, _fps)
                    && IsAnimationEqual(text.MaxWidth, prevItemFrame, currItemFrame, itemLength, _fps);

            case VoiceItem voice:
                return IsVoiceJimakuStaticBetween(voice, voice.Character, prevItemFrame, currItemFrame, itemLength);

            case ShapeItem shape:
                if (shape.ShapeParameter is not GeometryShapeParameterBase geometry)
                {
                    return false;
                }

                if (geometry is Animatable brushAnimatable && !HasOnlyDeterministicBrushes(brushAnimatable))
                {
                    return false;
                }

                if (geometry.ToParameterHashCode(prevItemFrame, itemLength, _fps).ToHashCode()
                    != geometry.ToParameterHashCode(currItemFrame, itemLength, _fps).ToHashCode())
                {
                    return false;
                }

                return geometry is not Animatable shapeAnimatable
                    || AreAnimatablesEqual(shapeAnimatable, prevItemFrame, currItemFrame, itemLength, _fps);

            case TachieItem:
                if (renderedSource is null)
                {
                    return false;
                }

                itemSources ??= YmmInternals.CollectItemSources(renderedSource);
                return itemSources.TryGetValue(item, out var tachieSource) && YmmInternals.IsTachieStatic(tachieSource);

            default:
                // VideoItem, EffectItem, SceneItem, custom plugin items etc. are never skipped.
                return false;
        }
    }

    private bool IsVoiceJimakuStaticBetween(VoiceItem voice, Character? character, int prevItemFrame, int currItemFrame, int itemLength)
    {
        var useCharacter = voice.JimakuVisibility != JimakuVisibility.Custom;
        if (useCharacter && character is null)
        {
            return false;
        }

        var displayInterval = useCharacter ? character!.DisplayInterval : voice.DisplayInterval;
        var hideInterval = useCharacter ? character!.HideInterval : voice.HideInterval;
        if (displayInterval > 0 || hideInterval > 0 || HasControlTag(voice.Serif))
        {
            return false;
        }

        var fontSize = useCharacter ? character!.FontSize : voice.FontSize;
        var lineHeight = useCharacter ? character!.LineHeight2 : voice.LineHeight2;
        var letterSpacing = useCharacter ? character!.LetterSpacing2 : voice.LetterSpacing2;
        var maxWidth = useCharacter ? character!.MaxWidth : voice.MaxWidth;
        return IsAnimationEqual(fontSize, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(lineHeight, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(letterSpacing, prevItemFrame, currItemFrame, itemLength, _fps)
            && IsAnimationEqual(maxWidth, prevItemFrame, currItemFrame, itemLength, _fps);
    }

    private bool IsFaceItemStaticBetween(IItem faceItem, int prevFrame, int currFrame)
    {
        var itemLength = Math.Max(1, faceItem.Length);
        var prevItemFrame = Math.Max(0, prevFrame - faceItem.Frame);
        var currItemFrame = Math.Max(0, currFrame - faceItem.Frame);

        IEnumerable<IVideoEffect> faceEffects;
        Animatable? faceParam;
        switch (faceItem)
        {
            case TachieFaceItem face:
                faceEffects = face.TachieFaceEffects;
                faceParam = face.TachieFaceParameter as Animatable;
                break;

            case VoiceItem voice:
                // Active voice item may animate lip-sync; do not skip during voice playback.
                return false;

            default:
                return false;
        }

        if (faceParam is not null && !AreAnimatablesEqual(faceParam, prevItemFrame, currItemFrame, itemLength, _fps))
        {
            return false;
        }

        foreach (var effect in faceEffects)
        {
            if (!effect.IsEnabled)
            {
                continue;
            }

            if (!IsDeterministicEffect(effect))
            {
                return false;
            }

            if (effect is Animatable animatable && !AreAnimatablesEqual(animatable, prevItemFrame, currItemFrame, itemLength, _fps))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsDeterministicEffect(IVideoEffect effect)
    {
        return effect.GetType().FullName is { } fullName
            && DeterministicStandardEffects.Contains(fullName)
            && (effect is not Animatable animatable || HasOnlyDeterministicBrushes(animatable));
    }

    internal static bool HasOnlyDeterministicBrushes(Animatable animatable)
    {
        foreach (var child in YmmInternals.GetAnimatables(animatable))
        {
            var ok = child switch
            {
                Brush brush => IsDeterministicBrushParameter(brush.Parameter),
                IBrushParameter brushParam => IsDeterministicBrushParameter(brushParam),
                Animatable nested => HasOnlyDeterministicBrushes(nested),
                _ => true
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDeterministicBrushParameter(IBrushParameter? parameter)
    {
        if (parameter is null)
        {
            return true;
        }

        var type = parameter.GetType();
        if (type.FullName == "YukkuriMovieMaker.Brush.NoiseBrushParameter")
        {
            return false;
        }

        var asmName = type.Assembly.GetName().Name;
        return asmName is not null
            && (asmName.Equals("YukkuriMovieMaker", StringComparison.Ordinal)
                || asmName.StartsWith("YukkuriMovieMaker.", StringComparison.Ordinal));
    }

    private static bool IsActiveAt(IItem item, int frame)
    {
        return frame >= item.Frame && frame < item.Frame + Math.Max(1, item.Length);
    }

    private static bool IsFadeStatic(double fadeIn, double fadeOut, int prevItemFrame, int currItemFrame, int length, int fps)
    {
        if (fadeIn > 0)
        {
            var fadeInFrames = (int)Math.Ceiling(fadeIn * fps);
            if (prevItemFrame < fadeInFrames || currItemFrame < fadeInFrames)
            {
                return false;
            }
        }

        if (fadeOut > 0)
        {
            var fadeOutStart = length - (int)Math.Ceiling(fadeOut * fps);
            if (prevItemFrame >= fadeOutStart || currItemFrame >= fadeOutStart)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAnimationEqual(Animation? anim, int prevFrame, int currFrame, int length, int fps)
    {
        if (anim is null)
        {
            return true;
        }

        return anim.GetValue(prevFrame, length, fps).Equals(anim.GetValue(currFrame, length, fps));
    }

    private static bool AreAnimatablesEqual(Animatable animatable, int prevFrame, int currFrame, int length, int fps)
    {
        foreach (var child in YmmInternals.GetAnimatables(animatable))
        {
            switch (child)
            {
                case Animation anim:
                    if (!IsAnimationEqual(anim, prevFrame, currFrame, length, fps))
                    {
                        return false;
                    }
                    break;

                case Animatable nested:
                    if (!AreAnimatablesEqual(nested, prevFrame, currFrame, length, fps))
                    {
                        return false;
                    }
                    break;
            }
        }

        return true;
    }

    private static bool HasControlTag(string? text)
    {
        return !string.IsNullOrEmpty(text) && text.Contains('<');
    }
}
