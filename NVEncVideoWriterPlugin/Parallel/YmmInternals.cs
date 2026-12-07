using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;

namespace NVEncVideoWriterPlugin.Parallel;

internal static class YmmInternals
{
    internal readonly record struct TimelineResourceEntry(
        IVideoItem Item,
        ISource Source,
        IGraphicsDevicesAndContext Devices,
        object EffectedItemSource,
        int ParentEffectCount);

    private const string MainViewModelTypeName = "YukkuriMovieMaker.ViewModels.MainViewModel";
    private const string MainModelTypeName = "YukkuriMovieMaker.Project.MainModel";
    private const string CommandLineEncoderTypeName = "YukkuriMovieMaker.CommandLine.CommandLineEncoder";
    private const string CharacterSettingsTypeName = "YukkuriMovieMaker.Settings.CharacterSettings";
    private const string TimelineSourceTypeName = "YukkuriMovieMaker.Player.Video.TimelineSource";
    private const string EffectedItemSourceTypeName = "YukkuriMovieMaker.Player.Video.EffectedItemSource";
    private const string SourceOutputTypeName = "YukkuriMovieMaker.Player.Video.SourceOutput";
    private const string TachieSourceTypeName = "YukkuriMovieMaker.Player.Video.Items.TachieSource";
    private const string SimpleTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.SimpleTachie.SimpleTachieSource";
    private const string PsdTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.Psd.PsdTachieSource";
    private const string AnimationTachieSourceTypeName = "YukkuriMovieMaker.Plugin.Tachie.AnimationTachie.AnimationTachieSource";
    private const string AnimationTachieCharacterParameterTypeName = "YukkuriMovieMaker.Plugin.Tachie.AnimationTachie.AnimationTachieCharacterParameter";

    private static readonly Assembly YmmAssembly = typeof(Scene).Assembly;
    private static readonly Type? MainViewModelType = YmmAssembly.GetType(MainViewModelTypeName);
    private static readonly Type? MainModelType = YmmAssembly.GetType(MainModelTypeName);
    private static readonly Type? CommandLineEncoderType = YmmAssembly.GetType(CommandLineEncoderTypeName);
    private static readonly Type? CharacterSettingsType = YmmAssembly.GetType(CharacterSettingsTypeName);

    private static readonly PropertyInfo? MainViewModelModelProp =
        MainViewModelType?.GetProperty("Model", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
    private static readonly FieldInfo? MainViewModelModelField =
        MainViewModelType?.GetField("model", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly PropertyInfo? MainModelTimelineProp =
        MainModelType?.GetProperty("Timeline", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? MainModelScenesProp =
        MainModelType?.GetProperty("Scenes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly MethodInfo? CommandLineTryParseMethod =
        CommandLineEncoderType?.GetMethod("TryParseArguments", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
    private static readonly MethodInfo? CommandLinePrepareScenesMethod =
        CommandLineEncoderType?.GetMethod("PrepareScenesAsync", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);

    private static readonly PropertyInfo? CharacterSettingsDefaultProp =
        CharacterSettingsType is not null
            ? typeof(SettingsBase<>).MakeGenericType(CharacterSettingsType)
                .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
            : null;
    private static readonly PropertyInfo? CharacterSettingsLoadModeProp =
        CharacterSettingsType?.GetProperty("LoadMode", BindingFlags.Public | BindingFlags.Instance);

    private static readonly MethodInfo? AnimatableGetAnimatablesMethod =
        typeof(Animatable).GetMethod("GetAnimatables", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

    private static readonly FieldInfo? TimelineResourcesField =
        YmmAssembly.GetType(TimelineSourceTypeName)?.GetField("timelineResources", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? EffectedItemSourceProp =
        YmmAssembly.GetType(EffectedItemSourceTypeName)?.GetProperty("Source", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? EffectedItemDevicesField =
        YmmAssembly.GetType(EffectedItemSourceTypeName)?.GetField("devices", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? EffectedItemParentEffectsProp =
        YmmAssembly.GetType(EffectedItemSourceTypeName)?.GetProperty("ParentEffects", BindingFlags.Public | BindingFlags.Instance);
    private static readonly PropertyInfo? SourceOutputDrawingEffectProp =
        YmmAssembly.GetType(SourceOutputTypeName)?.GetProperty("DrawingEffect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? TachieSourceInnerField =
        YmmAssembly.GetType(TachieSourceTypeName)?.GetField("source", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly ConcurrentDictionary<(Type, string), FieldInfo?> FieldCache = new();
    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> PropCache = new();

    private static readonly string[] AnimationTachieLayerFields =
    [
        "back3Layer", "back2Layer", "back1Layer", "bodyLayer", "complexionLayer", "hairLayer",
        "mouthLayer", "eyeLayer", "eyebrowLayer", "opacityHair", "etc3Layer", "etc2Layer", "etc1Layer"
    ];

    public static bool IsAvailable()
    {
        return MainViewModelType is not null
            && MainModelType is not null
            && (MainViewModelModelProp is not null || MainViewModelModelField is not null)
            && MainModelTimelineProp is not null
            && MainModelScenesProp is not null
            && AnimatableGetAnimatablesMethod is not null;
    }

    public static bool TryLocateScene(VideoInfo videoInfo, out Scene? scene, out bool fromCommandLine, out string reason)
    {
        scene = null;
        fromCommandLine = false;
        reason = string.Empty;

        try
        {
            var app = Application.Current;
            if (app is not null)
            {
                var guiScene = app.Dispatcher.Invoke(() => FindSceneInWindows(app, videoInfo));
                if (guiScene is not null)
                {
                    scene = guiScene;
                    return true;
                }
            }

            if (TryLoadSceneFromCommandLine(videoInfo, out var cliScene, out var cliReason))
            {
                scene = cliScene;
                fromCommandLine = true;
                return true;
            }

            reason = cliReason ?? "対象のシーンが見つかりませんでした。";
            return false;
        }
        catch (Exception ex)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static IEnumerable<IAnimatable> GetAnimatables(Animatable animatable)
    {
        if (AnimatableGetAnimatablesMethod is null)
        {
            return [];
        }

        return AnimatableGetAnimatablesMethod.Invoke(animatable, null) as IEnumerable<IAnimatable> ?? [];
    }

    public static Dictionary<IVideoItem, ISource> CollectItemSources(ITimelineSource timelineSource)
    {
        var result = new Dictionary<IVideoItem, ISource>();
        if (TimelineResourcesField is null || EffectedItemSourceProp is null)
        {
            return result;
        }

        if (timelineSource.GetType().FullName != TimelineSourceTypeName)
        {
            return result;
        }

        if (TimelineResourcesField.GetValue(timelineSource) is not IDictionary resources)
        {
            return result;
        }

        foreach (DictionaryEntry entry in resources)
        {
            if (entry.Key is IVideoItem item && entry.Value is not null)
            {
                if (EffectedItemSourceProp.GetValue(entry.Value) is ISource source)
                {
                    result[item] = source;
                }
            }
        }

        return result;
    }

    public static IEnumerable<TimelineResourceEntry> EnumerateTimelineResources(ITimelineSource timelineSource)
    {
        if (TimelineResourcesField is null || EffectedItemSourceProp is null || EffectedItemDevicesField is null)
        {
            yield break;
        }

        if (timelineSource.GetType().FullName != TimelineSourceTypeName)
        {
            yield break;
        }

        if (TimelineResourcesField.GetValue(timelineSource) is not IDictionary resources)
        {
            yield break;
        }

        foreach (DictionaryEntry entry in resources)
        {
            if (entry.Key is not IVideoItem item || entry.Value is null)
            {
                continue;
            }

            if (EffectedItemSourceProp.GetValue(entry.Value) is not ISource source)
            {
                continue;
            }

            if (EffectedItemDevicesField.GetValue(entry.Value) is not IGraphicsDevicesAndContext devices)
            {
                continue;
            }

            var parentCount = GetParentEffectCount(entry.Value);
            yield return new TimelineResourceEntry(item, source, devices, entry.Value, parentCount);
        }
    }

    public static int GetParentEffectCount(object effectedItemSource)
    {
        return EffectedItemParentEffectsProp?.GetValue(effectedItemSource) is ICollection parentEffects
            ? parentEffects.Count
            : 0;
    }

    public static bool TryReplaceSourceOutputDrawingEffect(ISourceOutput output, IVideoEffectProcessor replacement)
    {
        if (output.GetType().FullName != SourceOutputTypeName)
        {
            return false;
        }

        if (SourceOutputDrawingEffectProp?.GetSetMethod(true) is { } setter)
        {
            setter.Invoke(output, [replacement]);
            return true;
        }

        return false;
    }

    public static bool TryGetTachieStateHash(ISource source, out long stateHash)
    {
        stateHash = 0;
        if (TachieSourceInnerField is null || source.GetType().FullName != TachieSourceTypeName)
        {
            return false;
        }

        var inner = TachieSourceInnerField.GetValue(source);
        if (inner is null)
        {
            stateHash = 1;
            return true;
        }

        var type = inner.GetType();
        switch (type.FullName)
        {
            case SimpleTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "videoSource", out var videoSource) || videoSource is not null)
                {
                    return false;
                }

                if (!TryGetPrivateField(type, inner, "isEmptyOutput", out var isEmptyObj)
                    || !TryGetPrivateField(type, inner, "filePath", out var filePathObj))
                {
                    return false;
                }

                var hash = new HashCode();
                hash.Add(1);
                hash.Add(isEmptyObj as bool? ?? false);
                hash.Add(filePathObj as string);
                stateHash = hash.ToHashCode();
                return true;
            }
            case PsdTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "isCleared", out var isClearedObj)
                    || !TryGetPrivateField(type, inner, "filePath", out var filePathObj))
                {
                    return false;
                }

                if (isClearedObj is true)
                {
                    stateHash = HashCode.Combine(2, true, filePathObj as string);
                    return true;
                }

                return false;
            }
            default:
                return false;
        }
    }

    public static bool IsTachieStatic(ISource source)
    {
        if (TachieSourceInnerField is null || source.GetType().FullName != TachieSourceTypeName)
        {
            return false;
        }

        var inner = TachieSourceInnerField.GetValue(source);
        if (inner is null)
        {
            return true;
        }

        var type = inner.GetType();
        switch (type.FullName)
        {
            case SimpleTachieSourceTypeName:
                // Video-based tachie changes every frame.
                return TryGetPrivateField(type, inner, "videoSource", out var videoSource) && videoSource is null;

            case PsdTachieSourceTypeName:
                // Blinking/lip-sync PSD tachie may animate; treat as static only when cleared.
                return TryGetPrivateField(type, inner, "isCleared", out var isCleared) && isCleared is true;

            case AnimationTachieSourceTypeName:
            {
                if (!TryGetPrivateField(type, inner, "characterParameter", out var charParam) || charParam is null)
                {
                    return false;
                }

                var cpType = charParam.GetType();
                if (cpType.FullName != AnimationTachieCharacterParameterTypeName)
                {
                    return false;
                }

                if (TryGetPublicProperty(cpType, charParam, "IsBlinkEnabled", out var blinkObj) && blinkObj is true)
                {
                    return false;
                }

                foreach (var layerField in AnimationTachieLayerFields)
                {
                    if (TryGetPrivateField(type, inner, layerField, out var layerObj) && layerObj is not null)
                    {
                        var layerType = layerObj.GetType();
                        if (TryGetPrivateField(layerType, layerObj, "videoSource", out var lv) && lv is not null)
                        {
                            return false;
                        }
                    }
                }

                return true;
            }

            default:
                return false;
        }
    }

    private static Scene? FindSceneInWindows(Application app, VideoInfo videoInfo)
    {
        foreach (var window in app.Windows.OfType<Window>())
        {
            var dc = window.DataContext;
            if (dc is null || dc.GetType().FullName != MainViewModelTypeName)
            {
                continue;
            }

            var model = MainViewModelModelProp?.GetValue(dc) ?? MainViewModelModelField?.GetValue(dc);
            if (model is null)
            {
                continue;
            }

            var timeline = MainModelTimelineProp?.GetValue(model) as Timeline;
            var scenes = MainModelScenesProp?.GetValue(model) as Scenes;
            if (timeline is null || scenes is null)
            {
                continue;
            }

            if (ReferenceEquals(timeline.VideoInfo, videoInfo))
            {
                return new Scene(timeline, scenes, []);
            }
        }

        return null;
    }

    private static bool TryLoadSceneFromCommandLine(VideoInfo videoInfo, out Scene? scene, out string? reason)
    {
        scene = null;
        reason = null;

        if (CommandLineTryParseMethod is null || CommandLinePrepareScenesMethod is null)
        {
            reason = "CLI シーン読み込み API が利用できません。";
            return false;
        }

        var args = Environment.GetCommandLineArgs();
        var invokeArgs = new object?[] { args, null, null };
        var parsed = CommandLineTryParseMethod.Invoke(null, invokeArgs) is true;
        if (!parsed || invokeArgs[1] is not string inputPath || string.IsNullOrWhiteSpace(inputPath))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullPath))
        {
            reason = $"プロジェクトファイルが見つかりません: {fullPath}";
            return false;
        }

        var project = YukkuriMovieMaker.Json.Json.Load<Project>(fullPath);
        if (project is null)
        {
            reason = $"プロジェクトの読み込みに失敗しました: {fullPath}";
            return false;
        }

        project.LoadOldTimeline();
        project.ReplaceFilePath(fullPath);

        if (CharacterSettingsDefaultProp is not null && CharacterSettingsLoadModeProp is not null)
        {
            var defaultSettings = CharacterSettingsDefaultProp.GetValue(null);
            if (defaultSettings is not null && CharacterSettingsLoadModeProp.GetValue(defaultSettings) is CharacterLoadMode loadMode)
            {
                project.Migrate(loadMode);
            }
        }

        if (project.Timelines.Count == 0)
        {
            reason = "プロジェクトにタイムラインが含まれていません。";
            return false;
        }

        var prepareTask = CommandLinePrepareScenesMethod.Invoke(null, [project]) as Task<Scenes>;
        if (prepareTask is null)
        {
            reason = "シーンの準備に失敗しました。";
            return false;
        }

        var scenes = Task.Run(() => prepareTask).GetAwaiter().GetResult();
        var index = Math.Clamp(project.SelectedTimelineIndex, 0, project.Timelines.Count - 1);
        var timeline = project.Timelines[index];
        var candidate = new Scene(timeline, scenes, []);
        if (candidate.Timeline.VideoInfo.Width != videoInfo.Width
            || candidate.Timeline.VideoInfo.Height != videoInfo.Height
            || candidate.Timeline.VideoInfo.FPS != videoInfo.FPS
            || candidate.Timeline.VideoInfo.Hz != videoInfo.Hz)
        {
            reason = "CLI プロジェクトの映像設定が一致しません。";
            return false;
        }

        scene = candidate;
        return true;
    }

    private static bool TryGetPrivateField(Type type, object instance, string name, out object? value)
    {
        var field = FieldCache.GetOrAdd((type, name), static key =>
        {
            for (var current = key.Item1; current is not null; current = current.BaseType)
            {
                var found = current.GetField(key.Item2, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        });

        if (field is null)
        {
            value = null;
            return false;
        }

        value = field.GetValue(instance);
        return true;
    }

    private static bool TryGetPublicProperty(Type type, object instance, string name, out object? value)
    {
        var prop = PropCache.GetOrAdd((type, name), static key =>
            key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance));

        if (prop is null)
        {
            value = null;
            return false;
        }

        value = prop.GetValue(instance);
        return true;
    }
}
