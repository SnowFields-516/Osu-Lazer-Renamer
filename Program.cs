using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Collections.Generic;
using Realms;

class Program
{
    // =========================================================================
    // ⚠️ [설정] 본인의 실제 녹화 영상 저장 폴더 경로로 바꿔주세요.
    // =========================================================================
    static string VideoDir = @"E:\Osu!Mania\test_folder"; 

    static string RealmPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 
        "osu", 
        "client.realm"
    );

    // DB 점수 정보를 미리 정제하여 담는 내부 클래스
    class ParsedScore
    {
        public DateTimeOffset Date { get; set; }
        public string Artist { get; set; } = "Unknown";
        public string Title { get; set; } = "Unknown";
        public string Diff { get; set; } = "Unknown";
        public double Stars { get; set; }
        public double AccTruncated { get; set; }
        public int MissCount { get; set; }
        public int TotalHits { get; set; }
        public int RankVal { get; set; } = -1;
        public long ScoreVal { get; set; }
        public string ModsStr { get; set; } = "";

        // FC 판단: Miss가 0개이고 노트를 최소 1개 이상 타격한 경우
        public bool IsFC => MissCount == 0 && TotalHits > 0;
    }

    static void Main()
    {
        if (!File.Exists(RealmPath))
        {
            Console.WriteLine($"❌ client.realm DB 파일을 찾을 수 없습니다: {RealmPath}");
            return;
        }

        if (!Directory.Exists(VideoDir))
        {
            Console.WriteLine($"❌ 영상 저장 폴더를 찾을 수 없습니다: {VideoDir}");
            return;
        }

        // DB Lock 방지를 위한 임시 복사본 생성
        string tempRealm = Path.Combine(Path.GetTempPath(), "osu_temp.realm");
        try
        {
            File.Copy(RealmPath, tempRealm, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ DB 파일 임시 복사 실패: {ex.Message}");
            return;
        }

        List<ParsedScore> parsedScores = new List<ParsedScore>();

        try
        {
            var config = new RealmConfiguration(tempRealm) 
            { 
                IsReadOnly = true,
                IsDynamic = true
            };
            using var realm = Realm.GetInstance(config);

            var rawScores = realm.DynamicApi.All("Score").ToList();
            Console.WriteLine($"📊 DB에서 총 {rawScores.Count}개의 점수 기록을 읽어왔습니다.");

            foreach (var s in rawScores)
            {
                try
                {
                    DateTimeOffset date = GetDateTimeOffset(s, "Date");
                    if (date == DateTimeOffset.MinValue) continue;

                    // Beatmap & Metadata 동적 수색
                    var beatmap = GetDynamicObject(s, "BeatmapInfo", "Beatmap");
                    var metadata = GetDynamicObject(beatmap, "Metadata", "BeatmapMetadata");

                    string artist = GetDynamicString(metadata, "Artist", "ArtistUnicode");
                    string title = GetDynamicString(metadata, "Title", "TitleUnicode");
                    string diff = GetDynamicString(beatmap, "DifficultyName");
                    double stars = GetDynamicDouble(beatmap, "StarRating");

                    // Statistics 판정 수치 추출
                    var (pf, gr, gd, ok, mh, ms) = ExtractStatistics(s);
                    int totalHits = pf + gr + gd + ok + mh;

                    // Rank 값 추출
                    int rankVal = GetDynamicInt(s, "Rank");

                    // Mods & CL 판단
                    string modsRaw = GetDynamicString(s, "Mods");
                    if (modsRaw == "Unknown") modsRaw = "";
                    var (modsStr, hasCL) = ParseMods(modsRaw);

                    // 💡 [정확도 분기] CL 모드인 경우 클래식 공식 수동 계산, 일반 모드는 DB Accuracy 직접 로드
                    double accPercent;
                    if (hasCL)
                    {
                        accPercent = CalcClassicAccuracy(pf, gr, gd, ok, mh, ms);
                    }
                    else
                    {
                        double rawAcc = GetDynamicDouble(s, "Accuracy");
                        accPercent = rawAcc <= 1.0 ? rawAcc * 100.0 : rawAcc;
                    }

                    double accTruncated = Math.Truncate(accPercent * 100.0) / 100.0; // 소수점 셋째 자리 버림

                    // 점수 (CL 모드는 LegacyTotalScore 우선)
                    long scoreVal = 0;
                    try
                    {
                        long? legacy = GetDynamicNullableLong(s, "LegacyTotalScore");
                        long total = GetDynamicLong(s, "TotalScore");
                        scoreVal = (hasCL && legacy.HasValue) ? legacy.Value : total;
                    }
                    catch
                    {
                        scoreVal = GetDynamicLong(s, "TotalScore");
                    }

                    parsedScores.Add(new ParsedScore
                    {
                        Date = date,
                        Artist = artist,
                        Title = title,
                        Diff = diff,
                        Stars = stars,
                        AccTruncated = accTruncated,
                        MissCount = ms,
                        TotalHits = totalHits,
                        RankVal = rankVal,
                        ScoreVal = scoreVal,
                        ModsStr = modsStr
                    });
                }
                catch
                {
                    // 손상된 개별 기록 스킵
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ Realm DB 파싱 중 오류 발생: {ex.Message}");
            return;
        }
        finally
        {
            if (File.Exists(tempRealm))
            {
                try { File.Delete(tempRealm); } catch {}
            }
        }

        Console.WriteLine($"✅ 유효한 점수 기록 {parsedScores.Count}개 정제 완료.\n");

        // 영상 파일 목록 가져오기
        string[] validExtensions = new[] { ".mkv", ".mp4", ".avi", ".flv" };
        var videoFiles = new DirectoryInfo(VideoDir)
            .GetFiles()
            .Where(f => validExtensions.Contains(f.Extension.ToLower()))
            .OrderByDescending(f => f.LastWriteTime)
            .ToList();

        if (!videoFiles.Any())
        {
            Console.WriteLine("❗ 변경할 영상 파일(.mkv, .mp4 등)이 폴더에 없습니다.");
            return;
        }

        Console.WriteLine($"🎬 영상 폴더에서 총 {videoFiles.Count}개의 영상 파일을 검사합니다...\n");

        // 1대1 엄격 매칭 알고리즘 (오차범위 60초 이내 최단거리 선점)
        var candidates = new List<(FileInfo video, ParsedScore score, double diff)>();

        foreach (var video in videoFiles)
        {
            foreach (var score in parsedScores)
            {
                double diff = Math.Abs((score.Date - video.LastWriteTime).TotalSeconds);
                if (diff <= 60)
                {
                    candidates.Add((video, score, diff));
                }
            }
        }

        var sortedCandidates = candidates.OrderBy(c => c.diff).ToList();

        var matchedVideos = new HashSet<string>();
        var matchedScores = new HashSet<ParsedScore>();
        var videoScoreMap = new Dictionary<FileInfo, ParsedScore>();

        foreach (var cand in sortedCandidates)
        {
            if (matchedVideos.Contains(cand.video.FullName) || matchedScores.Contains(cand.score))
            {
                continue;
            }

            matchedVideos.Add(cand.video.FullName);
            matchedScores.Add(cand.score);
            videoScoreMap[cand.video] = cand.score;
        }

        int successCount = 0;

        foreach (var videoFile in videoFiles)
        {
            try
            {
                if (!videoScoreMap.TryGetValue(videoFile, out var s))
                {
                    Console.WriteLine($"⏭️ [기록 없음 / 매칭 불개입] {videoFile.Name}");
                    continue;
                }

                // 파일명 금지 문자 정화 (슬래시/역슬래시 -> 소문자 l)
                string sanitize(string str)
                {
                    if (string.IsNullOrEmpty(str)) return "";
                    string rep = str.Replace("/", "l").Replace("\\", "l");
                    return Regex.Replace(rep, @"[*?:""<>|]", "").Trim();
                }

                // FC 확인 후 RankVal == 6 이면 SS, 아니면 FC
                string comboPart = s.IsFC ? (s.RankVal == 6 ? " SS" : " FC") : "";
                string scorePart = s.IsFC ? $" {(long)Math.Round(s.ScoreVal / 1000.0)}k" : "";
                string modsPart = string.IsNullOrEmpty(s.ModsStr) ? "" : $" {s.ModsStr}";
                string extension = videoFile.Extension;

                // 새 파일명 구성
                string newName = $"[★{s.Stars:F2}] {sanitize(s.Artist)} - {sanitize(s.Title)} [{sanitize(s.Diff)}] {s.AccTruncated:F2}%{comboPart}{scorePart}{modsPart}{extension}";
                string newPath = Path.Combine(VideoDir, newName);

                if (videoFile.FullName == newPath)
                {
                    Console.WriteLine($"⏭ [정확함 / 유지] {videoFile.Name}");
                    continue;
                }

                File.Move(videoFile.FullName, newPath);
                Console.WriteLine($"✅ [{videoFile.Name}]\n   └─> [{Path.GetFileName(newPath)}]");
                successCount++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ [{videoFile.Name}] 변경 중 예외 발생: {ex.Message}");
            }
        }

        Console.WriteLine($"\n🎉 총 {videoFiles.Count}개 중 {successCount}개 영상의 파일명이 설정되었습니다.");
    }

    // --- Classic Accuracy Calculator ---

    static double CalcClassicAccuracy(int pf, int gr, int gd, int ok, int mh, int ms)
    {
        int total = pf + gr + gd + ok + mh + ms;
        if (total == 0) return 0.0;

        // 클래식 모드 300점 만점 기준 정확도 산출 공식
        double num = 300.0 * pf + 300.0 * gr + 200.0 * gd + 100.0 * ok + 50.0 * mh;
        double den = 300.0 * total;
        return (num / den) * 100.0;
    }

    // --- Helpers ---

    static (int pf, int gr, int gd, int ok, int mh, int ms) ExtractStatistics(IRealmObjectBase scoreObj)
    {
        int pf = 0, gr = 0, gd = 0, ok = 0, mh = 0, ms = 0;
        try
        {
            var statsRaw = scoreObj.DynamicApi.Get<object>("Statistics");
            if (statsRaw is string jsonStr && !string.IsNullOrEmpty(jsonStr))
            {
                using var doc = JsonDocument.Parse(jsonStr);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.TryGetInt32(out int val))
                    {
                        string key = prop.Name.ToLowerInvariant();
                        if (key == "perfect") pf += val;
                        else if (key == "great") gr += val;
                        else if (key == "good") gd += val;
                        else if (key == "ok") ok += val;
                        else if (key == "meh") mh += val;
                        else if (key.Contains("miss")) ms += val;
                    }
                }
            }
            else
            {
                IDictionary<string, int>? dict = null;
                try { dict = scoreObj.DynamicApi.GetDictionary<int>("Statistics"); } catch {}

                if (dict != null)
                {
                    foreach (var kvp in dict)
                    {
                        string key = kvp.Key.ToLowerInvariant();
                        int val = kvp.Value;
                        if (key == "perfect") pf += val;
                        else if (key == "great") gr += val;
                        else if (key == "good") gd += val;
                        else if (key == "ok") ok += val;
                        else if (key == "meh") mh += val;
                        else if (key.Contains("miss")) ms += val;
                    }
                }
            }
        }
        catch {}

        return (pf, gr, gd, ok, mh, ms);
    }

    static int GetDynamicInt(IRealmObjectBase parent, string propName)
    {
        try { return parent.DynamicApi.Get<int>(propName); } catch {}
        try { return (int)parent.DynamicApi.Get<long>(propName); } catch {}
        return -1;
    }

    static IRealmObjectBase? GetDynamicObject(IRealmObjectBase? parent, params string[] candidateNames)
    {
        if (parent == null) return null;
        foreach (var name in candidateNames)
        {
            try
            {
                var val = parent.DynamicApi.Get<IRealmObjectBase>(name);
                if (val != null) return val;
            }
            catch {}

            try
            {
                var val = parent.DynamicApi.Get<IRealmObject>(name);
                if (val != null) return val;
            }
            catch {}
        }
        return null;
    }

    static string GetDynamicString(IRealmObjectBase? parent, params string[] candidateNames)
    {
        if (parent == null) return "Unknown";
        foreach (var name in candidateNames)
        {
            try
            {
                string? str = parent.DynamicApi.Get<string>(name);
                if (!string.IsNullOrWhiteSpace(str)) return str;
            }
            catch {}
        }
        return "Unknown";
    }

    static double GetDynamicDouble(IRealmObjectBase? parent, params string[] candidateNames)
    {
        if (parent == null) return 0.0;
        foreach (var name in candidateNames)
        {
            try { return parent.DynamicApi.Get<double>(name); } catch {}
            try { return (double)parent.DynamicApi.Get<float>(name); } catch {}
        }
        return 0.0;
    }

    static long GetDynamicLong(IRealmObjectBase parent, string propName)
    {
        try { return parent.DynamicApi.Get<long>(propName); } catch {}
        try { return Convert.ToInt64(parent.DynamicApi.Get<int>(propName)); } catch { return 0; }
    }

    static long? GetDynamicNullableLong(IRealmObjectBase parent, string propName)
    {
        try { return parent.DynamicApi.Get<long?>(propName); } catch { return null; }
    }

    static DateTimeOffset GetDateTimeOffset(IRealmObjectBase parent, string propName)
    {
        try { return parent.DynamicApi.Get<DateTimeOffset>(propName); } catch { return DateTimeOffset.MinValue; }
    }

    static (string modsStr, bool hasCL) ParseMods(string? jsonStr)
    {
        if (string.IsNullOrEmpty(jsonStr)) return ("", false);

        bool hasCL = false;
        var list = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(jsonStr);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string acronym = el.GetProperty("acronym").GetString() ?? "";
                if (string.IsNullOrEmpty(acronym)) continue;
                if (acronym == "CL") { hasCL = true; continue; }

                if (el.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("speed_change", out var speed))
                {
                    list.Add($"+{acronym} x{speed.GetDouble():G}");
                }
                else
                {
                    list.Add($"+{acronym}");
                }
            }
        }
        catch {}

        return (list.Any() ? $"[{string.Join(" ", list)}]" : "", hasCL);
    }
}