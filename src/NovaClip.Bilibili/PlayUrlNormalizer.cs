using System.Text.Json;
using System.Globalization;
using NovaClip.Core;

namespace NovaClip.Bilibili;

public sealed class PlayUrlNormalizer : IPlayUrlNormalizer
{
    private const int MaxResponseLength = 10_000_000;

    public ResolveResult Normalize(string json, PlayUrlContext context)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxResponseLength || context is null)
        {
            return ResolveResult.Failure(new AppError("RESOLVE_INVALID_RESPONSE", "B 站返回的数据格式暂时无法识别。", "PlayURL response was empty, oversized, or missing context.", true, "刷新页面后重试"));
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ResolveResult.Failure(new AppError("RESOLVE_INVALID_RESPONSE", "B 站返回的数据格式暂时无法识别。", "PlayURL response root was not an object.", true, "刷新页面后重试"));
            }
            if (IdentityConflicts(root, context)) return IdentityMismatch();
            var identity = AddIdentityEvidence(context, root);
            var code = GetInt64(root, "code") ?? 0;
            if (code != 0)
            {
                return ResolveResult.Failure(ToError(code, GetString(root, "message")));
            }

            var data = SelectData(root);
            if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || data.ValueKind != JsonValueKind.Object)
            {
                return ResolveResult.Failure(new AppError("RESOLVE_PLAYURL_NOT_FOUND", "没有找到可用的播放信息。", "PlayURL response did not contain data.", true, "刷新页面后重试"));
            }
            if (IdentityConflicts(data, identity)) return IdentityMismatch();
            identity = AddIdentityEvidence(identity, data);
            var drmProtected = HasDrmMarker(root) || HasDrmMarker(data);
            if (data.TryGetProperty("video_info", out var videoInfo)) data = videoInfo;
            if (data.ValueKind != JsonValueKind.Object)
                return ResolveResult.Failure(new AppError("RESOLVE_INVALID_RESPONSE", "B 站返回的数据格式暂时无法识别。", "PlayURL video_info was not an object.", true));

            // Preserve the observed request's identity as evidence; do not let a
            // mismatched body silently inherit the current browser's BV/CID.
            if (IdentityConflicts(data, identity)) return IdentityMismatch();
            identity = AddIdentityEvidence(identity, data);

            if (drmProtected || HasDrmMarker(data) || HasProtectedTracks(data))
                return ResolveResult.Failure(new AppError("RESOLVE_DRM_UNSUPPORTED", "当前视频使用 DRM 保护，暂不支持下载。", "PlayURL explicitly marked the media as DRM protected.", false, "请在 B 站播放器中观看"));

            var qualities = ParseQualityOptions(data);
            var tracks = new List<MediaTrack>();
            var legacySegments = new List<LegacyMediaSegment>();
            if (data.TryGetProperty("dash", out var dash) && dash.ValueKind == JsonValueKind.Object)
            {
                ParseTracks(dash, "video", TrackType.Video, tracks);
                ParseTracks(dash, "audio", TrackType.Audio, tracks);
            }
            if (data.TryGetProperty("durl", out var durl) && durl.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var segment in durl.EnumerateArray())
                {
                    var urls = ParseUrls(segment, "url", "backup_url", "backupUrl");
                    if (urls.Count == 0)
                    {
                        // DURL entries are sequential parts of one file. Returning a
                        // subset lets the remux succeed with missing footage.
                        legacySegments.Clear();
                        break;
                    }
                    legacySegments.Add(new LegacyMediaSegment(index++, urls, GetInt64(segment, "size") is long size && size > 0 ? size : null, GetDouble(segment, "length") is double length && length > 0 ? length / 1000 : null));
                }
            }

            if (tracks.Count == 0 && legacySegments.Count == 0)
            {
                return ResolveResult.Failure(new AppError("RESOLVE_PLAYURL_NOT_FOUND", "当前页面没有可下载的媒体轨道。", "Neither DASH nor DURL media data was found.", true, "确认视频可以正常播放"));
            }

            var media = new MediaDescriptor
            {
                Title = context.Title,
                PageUrl = context.PageUrl,
                Bvid = identity.Bvid,
                Aid = identity.Aid,
                Cid = identity.Cid,
                EpisodeId = identity.EpisodeId,
                EpisodeTitle = context.EpisodeTitle,
                IsBangumi = context.IsBangumi,
                Source = context.Source,
                PlayerQualityId = GetInt32(data, "quality"),
                QualityOptions = qualities,
                CodecOptions = tracks.Where(track => track.Type == TrackType.Video && track.CodecId.HasValue)
                    .DistinctBy(track => track.CodecId)
                    .Select(track => new CodecOption(track.CodecId!.Value, CodecName(track.CodecId) ?? track.Codec ?? "Auto"))
                    .ToArray(),
                Tracks = tracks,
                LegacySegments = legacySegments
            };
            return ResolveResult.Success(media);
        }
        catch (JsonException exception)
        {
            return ResolveResult.Failure(new AppError("RESOLVE_PARSE_CHANGED", "B 站返回的数据格式暂时无法识别。", exception.Message, true, "更新页面后重试", exception));
        }
        catch (InvalidOperationException exception)
        {
            return ResolveResult.Failure(new AppError("RESOLVE_PARSE_CHANGED", "B 站返回的数据格式暂时无法识别。", exception.Message, true, "更新页面后重试", exception));
        }
        catch (OverflowException exception)
        {
            return ResolveResult.Failure(new AppError("RESOLVE_PARSE_CHANGED", "B 站返回的数据格式暂时无法识别。", exception.Message, true, "更新页面后重试", exception));
        }
    }

    private static JsonElement SelectData(JsonElement root)
    {
        if (root.TryGetProperty("data", out var data)) return data;
        if (root.TryGetProperty("result", out var result)) return result;
        // window.__playinfo__ and hydrate player data also expose the PlayURL
        // object directly rather than inside a network response envelope.
        if (root.TryGetProperty("dash", out _) || root.TryGetProperty("durl", out _) || root.TryGetProperty("video_info", out _)) return root;
        return default;
    }

    private static void ParseTracks(JsonElement dash, string property, TrackType type, List<MediaTrack> tracks)
    {
        if (!dash.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) return;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var urls = ParseUrls(item, "base_url", "baseUrl", "backup_url", "backupUrl");
            if (urls.Count == 0) continue;
            var quality = GetInt32(item, "id") ?? GetInt32(item, "quality");
            var codec = GetString(item, "codecs") ?? GetString(item, "codec");
            var codecId = GetInt32(item, "codecid") ?? GetInt32(item, "codecs") ??
                (type == TrackType.Video ? VideoCodecId(codec) : null);
            tracks.Add(new MediaTrack
            {
                Type = type,
                TrackId = $"{type.ToString().ToLowerInvariant()}-{quality?.ToString(CultureInfo.InvariantCulture) ?? index.ToString(CultureInfo.InvariantCulture)}-{codecId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}",
                QualityId = quality,
                CodecId = codecId,
                Codec = codec ?? CodecName(codecId),
                Size = GetInt64(item, "size") is long size && size > 0 ? size : null,
                DurationSeconds = GetDouble(item, "duration") is double duration && duration > 0 ? duration / 1000 : null,
                Urls = urls
            });
            index++;
        }
    }

    private static List<MediaUrlCandidate> ParseUrls(JsonElement element, params string[] primaryNames)
    {
        var urls = new List<MediaUrlCandidate>();
        if (element.ValueKind != JsonValueKind.Object) return urls;
        foreach (var name in primaryNames)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && TryCreateMediaCandidate(value.GetString(), out var candidate)) urls.Add(candidate);
            if (element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && TryCreateMediaCandidate(item.GetString(), out candidate)) urls.Add(candidate);
                }
            }
        }
        return urls.DistinctBy(candidate => candidate.Url, StringComparer.Ordinal).ToList();
    }

    private static QualityOption[] ParseQualityOptions(JsonElement data)
    {
        Dictionary<int, string?> labels = [];
        var descriptions = data.TryGetProperty("accept_description", out var description) && description.ValueKind == JsonValueKind.Array
            ? description.EnumerateArray().ToArray() : [];
        if (data.TryGetProperty("accept_quality", out var quality) && quality.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in quality.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id))
                    labels.TryAdd(id, index < descriptions.Length && descriptions[index].ValueKind == JsonValueKind.String
                        ? descriptions[index].GetString() : null);
                index++;
            }
        }
        if (data.TryGetProperty("support_formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in formats.EnumerateArray())
            {
                if (GetInt32(item, "quality") is not int id || labels.GetValueOrDefault(id) is not null) continue;
                labels[id] = GetString(item, "new_description") ?? GetString(item, "display_desc");
            }
        }
        return labels.Select(pair => new QualityOption(pair.Key, pair.Value ?? QualityLabel(pair.Key))).ToArray();
    }

    private static int? VideoCodecId(string? codec)
    {
        if (codec is null) return null;
        if (codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase)) return 7;
        if (codec.StartsWith("hev", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("hvc", StringComparison.OrdinalIgnoreCase)) return 12;
        if (codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("av1", StringComparison.OrdinalIgnoreCase)) return 13;
        return null;
    }

    private static AppError ToError(long code, string? message) => code switch
    {
        -10403 or -403 or 6002003 => new AppError("RESOLVE_VIP_REQUIRED", "此视频需要拥有相应权限的账号才能播放。", "Account or content permission required.", false, "请在 B 站确认账号有权播放该内容"),
        -101 => new AppError("RESOLVE_LOGIN_REQUIRED", "请先在 B 站登录。", message ?? "Login required.", true, "在浏览器页登录 B 站"),
        _ => new AppError("RESOLVE_PLAYURL_ERROR", message ?? "B 站暂时无法提供播放信息。", $"Bilibili returned code {code}.", code >= 500, "刷新页面后重试")
    };

    private static string QualityLabel(int id) => id switch
    {
        16 => "360P 流畅",
        32 => "480P 标清",
        64 => "720P 准高清",
        80 => "1080P 高清",
        112 => "1080P 高码率",
        120 => "4K 超高清",
        125 => "HDR 真彩",
        _ => $"清晰度 {id}"
    };

    private static string? CodecName(int? id) => id switch { 7 => "AVC", 12 => "HEVC", 13 => "AV1", _ => null };
    private static bool IdentityConflicts(JsonElement data, PlayUrlContext context) =>
        Conflicts(context.Bvid, GetString(data, "bvid")) ||
        Conflicts(context.Aid, GetInt64(data, "avid") ?? GetInt64(data, "aid")) ||
        Conflicts(context.Cid, GetInt64(data, "cid")) ||
        Conflicts(context.EpisodeId, GetInt64(data, "ep_id") ?? GetInt64(data, "episode_id"));

    private static PlayUrlContext AddIdentityEvidence(PlayUrlContext context, JsonElement data) => context with
    {
        Bvid = context.Bvid ?? GetString(data, "bvid"),
        Aid = context.Aid ?? GetInt64(data, "avid") ?? GetInt64(data, "aid"),
        Cid = context.Cid ?? GetInt64(data, "cid"),
        EpisodeId = context.EpisodeId ?? GetInt64(data, "ep_id") ?? GetInt64(data, "episode_id")
    };

    private static ResolveResult IdentityMismatch() => ResolveResult.Failure(new AppError("RESOLVE_IDENTITY_MISMATCH",
        "播放信息与当前视频不一致。", "Observed request and response content identities conflicted.", true, "刷新页面后重试"));

    private static bool HasDrmMarker(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        if (GetInt64(value, "drm_tech_type") is > 0) return true;
        if (!value.TryGetProperty("is_drm", out var marker)) return false;
        return marker.ValueKind == JsonValueKind.True ||
            marker.ValueKind == JsonValueKind.Number && marker.TryGetInt64(out var number) && number > 0 ||
            marker.ValueKind == JsonValueKind.String &&
                (bool.TryParse(marker.GetString(), out var enabled) && enabled || GetInt64(value, "is_drm") is > 0);
    }

    private static bool HasProtectedTracks(JsonElement data)
    {
        if (data.TryGetProperty("dash", out var dash) && dash.ValueKind == JsonValueKind.Object)
        {
            foreach (var type in new[] { "video", "audio" })
                if (dash.TryGetProperty(type, out var tracks) && tracks.ValueKind == JsonValueKind.Array &&
                    tracks.EnumerateArray().Any(HasDrmMarker)) return true;
        }
        return data.TryGetProperty("durl", out var segments) && segments.ValueKind == JsonValueKind.Array &&
            segments.EnumerateArray().Any(HasDrmMarker);
    }

    private static bool Conflicts(string? expected, string? actual) => expected is not null && actual is not null && !BilibiliMediaIdentity.SameBvid(expected, actual);
    private static bool Conflicts(long? expected, long? actual) => expected.HasValue && actual.HasValue && expected != actual;
    private static bool TryCreateMediaCandidate(string? value, out MediaUrlCandidate candidate)
    {
        candidate = null!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16_384 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        candidate = new MediaUrlCandidate(uri.AbsoluteUri);
        return true;
    }

    private static string? GetString(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long? GetInt64(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) ? text : null;
    }

    private static int? GetInt32(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) ? text : null;
    }

    private static double? GetDouble(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var text) ? text : null;
    }
}
