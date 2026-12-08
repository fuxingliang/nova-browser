using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 小考线的本地存储。
/// <para>
/// 目录：<c>%DataRoot%\small-exam\</c>
/// <list type="bullet">
/// <item><c>index.json</c>：场次索引（只有 id 列表，按创建时间倒序）；</item>
/// <item><c>{场次Id}\session.json</c>：该场次的方案 + 答卷（<b>一场次一文件</b>，互不影响；</item>
/// <item><c>{场次Id}\papers|plan|crops\</c>：原图 / 方案底图 / 逐题切片。</item>
/// </list>
/// 旧版把所有场次塞在一个 <c>sessions.json</c> 里，单文件写坏就全丢；首次加载时自动拆分迁移，
/// 旧文件改名保留为 <c>sessions.json.bak</c>（<b>绝不删除</b>）。
/// </para>
/// </summary>
public static class SmallExamStore
{
    /// <summary>小考线根目录。</summary>
    public static string Root => Path.Combine(App.DataRoot, "small-exam");

    /// <summary>场次索引（只有 id 列表）。</summary>
    private static string IndexPath => Path.Combine(Root, "index.json");

    /// <summary>旧版单文件（仅用于迁移与备份）。</summary>
    private static string LegacyPath => Path.Combine(Root, "sessions.json");

    /// <summary>班级库文件（与场次无关，长期维护；老师录一次，每场考试勾选班级即可）。</summary>
    public static string ClassesFile => Path.Combine(Root, "classes.json");

    /// <summary>某场次的数据文件（方案 + 答卷）。</summary>
    public static string SessionFile(string sessionId) => Path.Combine(Root, sessionId, "session.json");

    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>已加载的全部场次（按创建时间倒序）。</summary>
    public static List<SmallExamSession> Sessions { get; private set; } = [];

    /// <summary>班级库（按班名排序；独立于场次，所有考试共用）。</summary>
    public static List<ClassRoster> Classes { get; private set; } = [];

    private static bool _loaded;
    private static bool _classesLoaded;
    /// <summary>本轮有老场次的扁平名册被迁进班级库 → 加载完统一落盘一次。</summary>
    private static bool _rosterMigrated;

    /// <summary>确保目录存在（各写入点先调用）。</summary>
    public static void EnsureRoot()
    {
        try { Directory.CreateDirectory(Root); } catch { /* 目录不可用由具体写入点报错 */ }
    }

    /// <summary>读取全部场次（幂等；索引缺失时自动从旧版单文件迁移，损坏则从空开始）。</summary>
    public static void Load()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            Sessions = [];
            _rosterMigrated = false;
            try
            {
                LoadClasses();
                if (File.Exists(IndexPath)) LoadFromIndex();
                else if (File.Exists(LegacyPath)) MigrateLegacy();
            }
            catch { /* 损坏则从空开始，不阻塞功能 */ }
            Sessions = Sessions.OrderByDescending(s => s.CreatedAt).ToList();
            // 老场次的扁平名册已迁进班级库：把班级库与场次一并落盘
            if (_rosterMigrated) { try { SaveClasses(); Save(); } catch { } }
        }
    }

    /// <summary>读取班级库（幂等）。</summary>
    public static void LoadClasses()
    {
        lock (Gate)
        {
            if (_classesLoaded) return;
            _classesLoaded = true;
            Classes = [];
            try
            {
                if (File.Exists(ClassesFile))
                    Classes = JsonSerializer.Deserialize<List<ClassRoster>>(File.ReadAllText(ClassesFile), JsonOpts) ?? [];
            }
            catch { Classes = []; }
        }
    }

    /// <summary>保存班级库（原子覆盖写）。</summary>
    public static void SaveClasses()
    {
        lock (Gate)
        {
            try { EnsureRoot(); WriteAtomic(ClassesFile, JsonSerializer.Serialize(Classes, JsonOpts)); }
            catch { /* 写失败不影响内存态，下次再试 */ }
        }
    }

    /// <summary>按 Id 找班（找不到返回 null）。</summary>
    public static ClassRoster? FindClass(string id)
    {
        LoadClasses();
        return id.Length == 0 ? null : Classes.FirstOrDefault(c => c.Id == id);
    }

    /// <summary>新建一个班（空名册）并落盘。</summary>
    public static ClassRoster CreateClass(string name, string term = "")
    {
        LoadClasses();
        var c = new ClassRoster { Name = name.Trim(), Term = term.Trim() };
        Classes.Add(c);
        SortClasses();
        SaveClasses();
        return c;
    }

    /// <summary>删除班级库里的一个班（只删库里的；已考过的场次有快照，不受影响）。</summary>
    public static void DeleteClass(ClassRoster c)
    {
        LoadClasses();
        Classes.Remove(c);
        SaveClasses();
    }

    /// <summary>更新某个班的名称/学期/名册并落盘（按班名重排）。</summary>
    public static void UpdateClass(ClassRoster c, string name, string term, List<RosterStudent> students)
    {
        LoadClasses();
        c.Name = name.Trim();
        c.Term = term.Trim();
        c.Students = students;
        SortClasses();
        SaveClasses();
    }

    /// <summary>
    /// 用云端那套班级整体替换本地班级库（"从云端恢复"用）。
    /// 只动班级库本身：已考过的场次有自己的名册快照，不受影响。
    /// </summary>
    public static void ReplaceClasses(List<ClassRoster> classes)
    {
        LoadClasses();
        Classes = classes;
        SortClasses();
        SaveClasses();
    }

    /// <summary>班级库按班名排序（中文按当前区域规则）。</summary>
    private static void SortClasses() =>
        Classes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));

    /// <summary>按班名找班（迁移老名册用；找不到返回 null）。</summary>
    private static ClassRoster? FindClassByName(string name)
    {
        LoadClasses();
        var n = name.Trim();
        return Classes.FirstOrDefault(c => string.Equals(c.Name.Trim(), n, StringComparison.Ordinal));
    }

    /// <summary>
    /// 老场次的扁平名册（<see cref="SmallExamSession.Roster"/>）迁进班级模型：
    /// ①建/补一个同名班级进班级库；②给该场次写一份名册快照；③清空旧字段（幂等）。
    /// </summary>
    private static void MigrateSessionRoster(SmallExamSession s)
    {
        s.Classes ??= [];
        s.Roster ??= [];
        if (s.Classes.Count > 0) { s.Roster = []; return; }   // 已是新格式
        if (s.Roster.Count == 0) return;                      // 本来就没名册

        var name = s.ClassName.Trim().Length > 0 ? s.ClassName.Trim() : s.Name.Trim();
        if (name.Length == 0) name = "未命名班级";
        var term = s.Term.Trim();

        var lib = FindClassByName(name);
        if (lib is null)
        {
            lib = new ClassRoster { Name = name, Term = term, Students = s.Roster };
            Classes.Add(lib);
            SortClasses();
            _rosterMigrated = true;
        }
        else if (lib.Students.Count == 0)
        {
            lib.Students = s.Roster;                          // 库里是空的才补，避免覆盖老师后来的修改
            _rosterMigrated = true;
        }

        s.Classes.Add(new SessionClass
        {
            ClassId = lib.Id,
            Name = lib.Name,
            Term = lib.Term,
            Students = s.Roster.Select(x => new RosterStudent { No = x.No, Name = x.Name }).ToList(),
        });
        s.Roster = [];
        _rosterMigrated = true;
    }

    /// <summary>
    /// 老数据修复：同一位考生的多页共用一摞（StackId），但第 2 页起常常只写了姓名，
    /// 学号/班级空着。成绩汇总、导出、批改图上云、手机看批改图都按「页」认人，
    /// 缺身份就会被拆成另一个人（落进「未分班」、批改图只剩一页）。
    /// 这里把整摞里第一个非空值补到缺的页上；姓名为空时填姓名，改过返回 true。
    /// </summary>
    private static bool RepairPageIdentities(SmallExamSession s)
    {
        var changed = false;
        foreach (var g in s.Papers.GroupBy(p => SmallExamStudentRow.KeyOf(s, p)).ToList())
        {
            var pages = g.OrderBy(p => p.PageNo).ThenBy(p => p.Seq).ToList();
            var no = pages.Select(p => p.StudentNo).FirstOrDefault(x => x.Length > 0) ?? "";
            var name = pages.Select(p => p.StudentName).FirstOrDefault(x => x.Length > 0) ?? "";
            var className = pages.Select(p => p.ClassName).FirstOrDefault(x => x.Length > 0) ?? "";
            var classId = pages.Select(p => p.ClassId).FirstOrDefault(x => x.Length > 0) ?? "";

            if (className.Length == 0)
            {
                foreach (var p in pages)
                {
                    var c = s.ClassOf(p);
                    if (c.Length > 0) { className = c; break; }
                }
            }
            // 连第 1 页都没记班级（老场次）：按名册里唯一同名的班兜底，同名跨班则不猜
            if (className.Length == 0 && name.Length > 0)
            {
                var hits = s.Classes
                    .Where(c => c.Name.Length > 0 && c.Students.Count(st => st.Name == name) == 1)
                    .ToList();
                if (hits.Count == 1) className = hits[0].Name;
            }
            if (classId.Length == 0 && className.Length > 0)
                classId = s.Classes.FirstOrDefault(c => c.Name == className)?.ClassId ?? "";

            foreach (var p in pages)
            {
                if (p.StudentName.Length == 0 && name.Length > 0) { p.StudentName = name; changed = true; }
                if (p.StudentNo.Length == 0 && no.Length > 0) { p.StudentNo = no; changed = true; }
                // 姓名与整摞不一致的页不补班级/学号，避免把别人的身份写到这一页
                if (p.StudentName.Length > 0 && name.Length > 0 && p.StudentName != name) continue;
                if (p.ClassName.Length == 0 && className.Length > 0) { p.ClassName = className; changed = true; }
                if (p.ClassId.Length == 0 && classId.Length > 0) { p.ClassId = classId; changed = true; }
            }
        }
        return changed;
    }

    private static void LoadFromIndex()
    {
        var ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(IndexPath), JsonOpts) ?? [];
        foreach (var id in ids)
        {
            var s = ReadSession(id);
            if (s is not null) Sessions.Add(s);
        }
        // 索引里没登记、但目录里存在的场次（索引丢失/被误删时兜底找回）
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var id = Path.GetFileName(dir);
            if (ids.Contains(id)) continue;
            var s = ReadSession(id);
            if (s is not null) Sessions.Add(s);
        }
        // 索引有、文件没了：顺手把索引修正，避免每次启动都找一遍
        if (Sessions.Count != ids.Count) Save();
    }

    private static SmallExamSession? ReadSession(string id)
    {
        try
        {
            var f = SessionFile(id);
            if (!File.Exists(f)) return null;
            var s = JsonSerializer.Deserialize<SmallExamSession>(File.ReadAllText(f), JsonOpts);
            if (s is null) return null;
            if (s.Id.Length == 0) s.Id = id;
            // 旧方案（单页）迁移为多页的第 1 页，保证已做的方案不作废
            try { s.Plan.NormalizePages(); } catch { /* 个别场次损坏不阻塞整体 */ }
            // 旧扁平名册迁移为「班级快照 + 班级库」
            try { MigrateSessionRoster(s); } catch { /* 同上 */ }
            // 老数据：第 2 页起常常只写了姓名，把整摞的班级/学号补回去
            try { if (RepairPageIdentities(s)) SaveSession(s); } catch { /* 同上 */ }
            return s;
        }
        catch { return null; }
    }

    /// <summary>旧版单文件 → 一场次一文件。写完索引后把旧文件改成 .bak 保留（不删除）。</summary>
    private static void MigrateLegacy()
    {
        var list = JsonSerializer.Deserialize<List<SmallExamSession>>(File.ReadAllText(LegacyPath), JsonOpts);
        if (list is null) return;
        foreach (var s in list) { try { s.Plan.NormalizePages(); } catch { } Sessions.Add(s); }
        foreach (var s in list) { try { MigrateSessionRoster(s); } catch { } }
        Save();
        if (_rosterMigrated) SaveClasses();
        try { File.Move(LegacyPath, LegacyPath + ".bak", overwrite: true); } catch { }
    }

    /// <summary>保存全部场次（索引 + 每场次一个文件，均原子覆盖写）。</summary>
    public static void Save()
    {
        lock (Gate)
        {
            try
            {
                EnsureRoot();
                WriteAtomic(IndexPath, JsonSerializer.Serialize(Sessions.Select(s => s.Id).ToList(), JsonOpts));
                foreach (var s in Sessions) SaveSession(s);
            }
            catch { /* 写失败不影响内存态，下次再试 */ }
        }
    }

    /// <summary>只保存某一场次（收到一张照片就落一次盘，不必重写其它场次）。</summary>
    public static void SaveSession(SmallExamSession s)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(SessionDir(s.Id));
                WriteAtomic(SessionFile(s.Id), JsonSerializer.Serialize(s, JsonOpts));
            }
            catch { /* 同上 */ }
        }
    }

    /// <summary>原子覆盖写（先写 .tmp 再改名，避免写一半掉电留下半个文件）。</summary>
    private static void WriteAtomic(string path, string json)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>某场次的目录（确保存在）。</summary>
    public static string SessionDir(string sessionId)
    {
        var dir = Path.Combine(Root, sessionId);
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    /// <summary>某场次的答卷目录（确保存在）。</summary>
    public static string PapersDir(string sessionId)
    {
        var dir = Path.Combine(SessionDir(sessionId), "papers");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    /// <summary>新建一个场次并落盘（追加到列表最前）。</summary>
    public static SmallExamSession Create(string name, string token = "")
    {
        Load();
        var s = new SmallExamSession
        {
            Name = string.IsNullOrWhiteSpace(name) ? "未命名小考" : name.Trim(),
            Token = token ?? "",
        };
        Sessions.Insert(0, s);
        Save();
        return s;
    }

    /// <summary>
    /// 把云端共享方案导入成本地场次：只含题框坐标与评分标准，不带任何图片；
    /// 导入后与自建方案权限一致，老师可按本班拍照情况调整底图和题框。
    /// </summary>
    public static SmallExamSession ImportShared(SharedExamInfo info, ExamPlan plan)
    {
        Load();
        plan.NormalizePages();
        plan.TemplateImage = "";
        plan.Questions = [];
        foreach (var p in plan.Pages)
        {
            p.TemplateImage = "";
            p.FrameRotation = 0;   // 导入的坐标都是「正确方向」，新底图直接按正确方向用
        }

        var s = new SmallExamSession
        {
            Name = info.Name.Length > 0 ? info.Name : "共享考试",
            Subject = info.Subject,
            Term = info.Term,
            ExamDate = DateTime.TryParse(info.ExamDate, out var d) ? d : null,
            SharedFromId = info.Id,
            SharedFromName = info.OwnerName,
            SharedOwnerUserNo = info.OwnerUserNo,
            SharedUpdatedAt = info.UpdatedAt,
            PlanReadOnly = false,
            Plan = plan,
        };
        Sessions.Insert(0, s);
        Save();
        return s;
    }

    /// <summary>删除一个场次（连同其目录）。</summary>
    public static void Delete(SmallExamSession s)
    {
        Load();
        Sessions.Remove(s);
        Save();
        try { if (Directory.Exists(SessionDir(s.Id))) Directory.Delete(SessionDir(s.Id), recursive: true); }
        catch { /* 占用/权限问题不阻塞删除记录 */ }
    }

    /// <summary>把上传的扫描件写入该场次的 papers 目录，返回相对场次目录的路径。文件名带页号，便于对账。</summary>
    public static string SavePaperImage(string sessionId, int seq, string studentNo, string studentName, int pageNo, byte[] bytes, string ext)
    {
        var dir = PapersDir(sessionId);
        var safeNo = Sanitize(studentNo);
        var safeName = Sanitize(studentName);
        var fileName = $"{seq}_{safeNo}_{safeName}_p{Math.Max(1, pageNo)}{ext}";
        var full = Path.Combine(dir, fileName);
        File.WriteAllBytes(full, bytes);
        return Path.Combine("papers", fileName).Replace('\\', '/');
    }

    /// <summary>删除场次目录下的某个相对文件（覆盖上传时清理旧图用）。</summary>
    public static void DeleteFile(string sessionId, string relative)
    {
        try
        {
            var abs = ToAbsolute(sessionId, relative);
            if (File.Exists(abs)) File.Delete(abs);
        }
        catch { /* 占用/权限不阻塞 */ }
    }

    /// <summary>场次目录下的相对路径 → 绝对路径。</summary>
    public static string ToAbsolute(string sessionId, string relative) =>
        Path.Combine(SessionDir(sessionId), relative.Replace('/', Path.DirectorySeparatorChar));

    private static string Sanitize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unknown";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(s.Trim().Where(c => !invalid.Contains(c)).ToArray());
        return cleaned.Length == 0 ? "unknown" : cleaned;
    }

    /// <summary>某份卷的逐题切片目录（P3 切割使用；确保存在）。</summary>
    public static string CropDir(string sessionId, int seq)
    {
        var dir = Path.Combine(SessionDir(sessionId), $"crops/q{seq}");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    /// <summary>
    /// 找一份卷里某道题的切图（相对场次目录）。
    /// <para>
    /// 文件名是 <c>crops/q{seq}/Q{题号}_{qid}.jpg</c>。题号被改过（手工改号、或把旧方案每页从 1 开始
    /// 的题号续编成全局连续）时，旧文件仍带着旧题号；这里按 qid 兜底找同目录下的 <c>Q*_{qid}.jpg</c>，
    /// 免得改号后已有切图在界面上「消失」。
    /// </para>
    /// </summary>
    public static string CropRel(string sessionId, int seq, string no, string qid)
    {
        var dirRel = $"crops/q{seq}";
        var exact = $"{dirRel}/Q{no}_{qid}.jpg";
        try
        {
            if (File.Exists(ToAbsolute(sessionId, exact))) return exact;
            var dir = Path.Combine(SessionDir(sessionId), dirRel.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) return exact;
            var hit = Directory.EnumerateFiles(dir, $"*_{qid}.jpg").OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
            if (hit is not null) return $"{dirRel}/{Path.GetFileName(hit)}";
        }
        catch { /* 读目录失败就按标准名返回 */ }
        return exact;
    }

    /// <summary>
    /// 某份卷「校正后的整页图」路径（去掉背景、拉正后真正用于切题的图）。
    /// 每次重新切割都会覆盖；供界面「无背景图」核对。
    /// </summary>
    public static string AlignedPath(string sessionId, int seq) =>
        Path.Combine(SessionDir(sessionId), "aligned", $"q{seq}.jpg");

    /// <summary>清掉某份卷的校正整页图（重拍覆盖/删除时调用，避免显示上一张照片的结果）。</summary>
    public static void ClearAligned(string sessionId, int seq)
    {
        try
        {
            var path = AlignedPath(sessionId, seq);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 占用/权限不阻塞 */ }
    }

    /// <summary>
    /// 清掉某份卷的旧切图。重拍覆盖后必须调用：否则切片文件仍是上一张照片切出来的，
    /// 核对切图/判分会拿旧图继续用。
    /// </summary>
    public static void ClearCrops(string sessionId, int seq)
    {
        try
        {
            var dir = Path.Combine(SessionDir(sessionId), $"crops/q{seq}");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { /* 占用/权限不阻塞 */ }
    }
}
