using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 小考线·云端同步（服务端接口见 <c>installer/server/patch_nova_rosters.py</c> 与 <c>patch_nova_scores.py</c>）。
/// <para>
/// 两类数据，隐私级别不同，用途也不同：
/// <list type="number">
///   <item><b>班级名册</b>（学号/姓名，公开信息）：老师维护、一键提交，手机端只读拉取；</item>
///   <item><b>成绩</b>（分数，隐私）：老师逐场次确认后才上传，供<b>家长查自己孩子</b>用；
///         家长凭证是"一个孩子一个绑定码"，由老师发出去。</item>
/// </list>
/// </para>
/// <para>
/// 两边都按校园账号隔离，且服务端只接受白名单字段——答卷图片等一律不落云端。
/// </para>
/// </summary>
public static class SmallExamCloud
{
    private const string PathClasses = "/nova/roster/classes";
    private const string PathClassRoster = "/nova/roster/class";
    private const string PathScoresUpload = "/nova/scores/upload";
    private const string PathScoresList = "/nova/scores/list";
    private const string PathBindings = "/nova/scores/bindings";
    private const string PathBindCode = "/nova/scores/bindcode";
    private const string PathBindCodes = "/nova/scores/bindcodes";
    private const string PathFamily = "/nova/scores/family";
    private const string PathUnbind = "/nova/scores/unbind";
    private const string PathExamShareCreate = "/nova/exam/share/create";
    private const string PathExamShareUpdate = "/nova/exam/share/update";
    private const string PathExamShareList = "/nova/exam/share/list";
    private const string PathExamShareJoin = "/nova/exam/share/join";
    private const string PathExamShareRevoke = "/nova/exam/share/revoke";

    /// <summary>共享方案统一用 camelCase（服务端白名单按 camelCase 校验），反序列化不区分大小写。</summary>
    private static readonly JsonSerializerOptions ShareJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>云端班级名册。</summary>
    public sealed class CloudRoster
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        /// <summary>服务端版本号（每次上传 +1）；0 = 云端还没有。</summary>
        public int Version { get; init; }
        public string UpdatedAt { get; init; } = "";
        public int ClassCount { get; init; }
        public int StudentCount { get; init; }
        public bool Empty { get; init; }
        public List<ClassRoster> Classes { get; init; } = [];

        public static CloudRoster Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>把本地班级库<b>整体覆盖</b>提交到云端（以电脑端为准）。</summary>
    public static async Task<CloudRoster> UploadAsync(CancellationToken ct = default)
    {
        var body = new { classes = SmallExamStore.Classes.Select(ToWire).ToList() };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathClasses, body, ct);
        return ok ? Read(data) : CloudRoster.Fail(error);
    }

    /// <summary>从云端拉取本账号的班级名册（不落盘，交给调用方决定怎么用）。</summary>
    public static async Task<CloudRoster> DownloadAsync(CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(PathClasses, ct);
        return ok ? Read(data) : CloudRoster.Fail(error);
    }

    /// <summary>把服务端返回的 JSON 读成 <see cref="CloudRoster"/>（上传/下载/查状态共用）。</summary>
    public static CloudRoster Read(JsonElement data)
    {
        var classes = new List<ClassRoster>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classes", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray()) classes.Add(FromWire(c));
        }
        var classCount = Int(data, "class_count");
        var studentCount = Int(data, "student_count");
        return new CloudRoster
        {
            Ok = true,
            Version = Int(data, "version"),
            UpdatedAt = Str(data, "updated_at"),
            ClassCount = classCount > 0 ? classCount : classes.Count,
            StudentCount = studentCount > 0 ? studentCount : classes.Sum(c => c.Students.Count),
            Empty = classes.Count == 0,
            Classes = classes,
        };
    }

    /// <summary>本地班级 → 云端格式（只带 id/名称/学期 + 学号/姓名；这是服务端白名单里的全部字段）。</summary>
    private static object ToWire(ClassRoster c) => new
    {
        id = c.Id,
        name = c.Name,
        term = c.Term,
        students = c.Students.Select(s => new { no = s.No, name = s.Name }).ToList(),
    };

    /// <summary>云端格式 → 本地班级（本地没有 Id 时补一个，保证列表/快照能对上）。</summary>
    private static ClassRoster FromWire(JsonElement c)
    {
        var id = Str(c, "id");
        var roster = new ClassRoster
        {
            Name = Str(c, "name"),
            Term = Str(c, "term"),
        };
        if (id.Length > 0) roster.Id = id;
        if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("students", out var st)
            && st.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in st.EnumerateArray())
            {
                var stu = new RosterStudent { No = Str(s, "no"), Name = Str(s, "name") };
                if (stu.No.Length == 0 && stu.Name.Length == 0) continue;
                roster.Students.Add(stu);
            }
        }
        return roster;
    }

    private static string Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    private static int Int(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static bool Bool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>云端状态一句话（给界面显示）。</summary>
    public static string Describe(CloudRoster r)
    {
        if (!r.Ok) return "云端：读取失败（" + CampusAuth.ErrorText(r.Error) + "）";
        if (r.Empty || r.Version == 0) return "云端：尚未上传过班级名册";
        var when = r.UpdatedAt.Length >= 16 ? r.UpdatedAt[..16].Replace('T', ' ') : r.UpdatedAt;
        return $"云端：{r.ClassCount} 个班 · {r.StudentCount} 人（{when} 上传，版本 {r.Version}）";
    }

    // ═══════════════════════ 校级班级名册（每校每班一份） ═══════════════════════

    /// <summary>全校共享的班级名册：同班各科老师看到同一份，班主任可写。</summary>
    public sealed class CanonRoster
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string ClassId { get; init; } = "";
        public string ClassName { get; init; } = "";
        public int Version { get; init; }
        public int StudentCount { get; init; }
        public bool CanEdit { get; init; }
        public bool Empty { get; init; }
        public List<RosterStudent> Students { get; init; } = [];

        public static CanonRoster Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>读某个班的全校名册（传本机班 id 也行，服务端会按班名对上校级那份）。</summary>
    public static async Task<CanonRoster> GetCanonRosterAsync(string classId, string className = "", CancellationToken ct = default)
    {
        var q = "?class_id=" + Uri.EscapeDataString(classId ?? "");
        if (!string.IsNullOrWhiteSpace(className)) q += "&class_name=" + Uri.EscapeDataString(className.Trim());
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(PathClassRoster + q, ct);
        if (!ok) return CanonRoster.Fail(error);
        var students = new List<RosterStudent>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("students", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in arr.EnumerateArray())
            {
                var stu = new RosterStudent { No = Str(s, "no"), Name = Str(s, "name") };
                if (stu.No.Length == 0 && stu.Name.Length == 0) continue;
                students.Add(stu);
            }
        }
        return new CanonRoster
        {
            Ok = true,
            ClassId = Str(data, "class_id"),
            ClassName = Str(data, "class_name"),
            Version = Int(data, "version"),
            StudentCount = Int(data, "student_count"),
            CanEdit = Bool(data, "can_edit"),
            Empty = Bool(data, "empty"),
            Students = students,
        };
    }

    /// <summary>
    /// 写全校名册（只有班主任 / 教务 / 管理员能写）。带 base_version 做冲突检测：
    /// 云端版本已经变了（别的班主任刚改过）就返回 roster_conflict，不覆盖。
    /// 返回值 Detail 是给人看的一句话说明。
    /// </summary>
    public static async Task<(bool Ok, string Error, int Version, string Detail)> SaveCanonRosterAsync(
        string classId, string className, string grade, int baseVersion,
        IEnumerable<RosterStudent> students, CancellationToken ct = default)
    {
        var body = new
        {
            class_id = classId ?? "",
            class_name = className ?? "",
            grade = grade ?? "",
            base_version = baseVersion,
            students = (students ?? Array.Empty<RosterStudent>())
                .Select(s => new { no = s.No ?? "", name = s.Name ?? "" }).ToList(),
        };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathClassRoster + "/save", body, ct);
        if (!ok) return (false, error, 0, "");
        if (!Bool(data, "ok"))
        {
            var code = Str(data, "error");
            var detail = code switch
            {
                "roster_conflict" => "全校名册已被"
                    + (Str(data, "updated_by_name") is { Length: > 0 } who ? who : "同事")
                    + "改成版本 " + Int(data, "version") + "，本次没有覆盖",
                "roster_dup_no" => "学号重复：" + JoinArr(data, "nos"),
                "roster_dup_name" => "有重名且都没填学号：" + JoinArr(data, "names"),
                "readonly" => "你不是这个班的班主任，不能改全校名册",
                "empty_roster" => "名单不能为空",
                _ => "",
            };
            return (false, code, Int(data, "version"), detail);
        }
        return (true, "", Int(data, "version"), "");
    }

    private static string JoinArr(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var arr)
            || arr.ValueKind != JsonValueKind.Array) return "";
        var parts = arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => (x.GetString() ?? "").Trim())
            .Where(x => x.Length > 0)
            .Take(8);
        return string.Join("、", parts);
    }

    // ═══════════════════════ 成绩上云 + 家长绑定 ═══════════════════════

    /// <summary>云端上的一个场次（老师侧列表用）。</summary>
    public sealed class CloudExam
    {
        public string ExamId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
        public string Date { get; init; } = "";
        public string ClassNames { get; init; } = "";
        public int StudentCount { get; init; }
        public int Version { get; init; }
        public string UpdatedAt { get; init; } = "";

        // ── 组织视角（1.9.40 起）：谁传的、我能怎么看 ──
        public int OwnerUserNo { get; init; }
        public string OwnerName { get; init; } = "";
        public bool Mine { get; init; }
        public bool CanEdit { get; init; }
        /// <summary>owner / school / grade / lead / subject（只能看汇总）。</summary>
        public string Access { get; init; } = "";
        public List<string> ClassIds { get; init; } = [];
        public double Full { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string OwnerText => Mine ? "我上传的" : (OwnerName.Length > 0 ? OwnerName + " 老师" : "同事");

        [System.Text.Json.Serialization.JsonIgnore]
        public string AccessText => Access switch
        {
            "owner" => "可改",
            "school" or "grade" or "lead" => "可看明细",
            "subject" => "只看汇总与本人班级",
            _ => "",
        };

        [System.Text.Json.Serialization.JsonIgnore]
        public string Display =>
            $"{(Grade.Length > 0 ? Grade + " · " : "")}{(Name.Length > 0 ? Name : "未命名")}"
            + $" · {(Subject.Length > 0 ? Subject : "未填科目")} · {(Date.Length > 0 ? Date : "未填日期")}"
            + $" · {StudentCount} 人";
    }

    /// <summary>当前账号的成绩视角（学校 / 职务 / 任教 / 可筛选的班级与老师）。</summary>
    public sealed class ScoreScope
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public int UserNo { get; init; }
        public string OrgCode { get; init; } = "";
        public string OrgName { get; init; } = "";
        public string AccessSummary { get; init; } = "";
        public bool CanManageRoles { get; init; }
        public List<OrgRole> Roles { get; init; } = [];
        public List<TeachingItem> Teaching { get; init; } = [];
        public List<ScopeClass> Classes { get; init; } = [];
        public List<ScopeClass> AllClasses { get; init; } = [];
        public List<ScopeTeacher> Teachers { get; init; } = [];

        public static ScoreScope Fail(string error) => new() { Ok = false, Error = error };
    }

    public sealed class TeachingItem
    {
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
    }

    public sealed class ScopeClass
    {
        public string ClassId { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Display => (Grade.Length > 0 ? Grade + " · " : "") + ClassName;
    }

    public sealed class ScopeTeacher
    {
        public int UserNo { get; init; }
        public string Name { get; init; } = "";
        public List<TeachingItem> Teaching { get; init; } = [];
        public string Display => (Name.Length > 0 ? Name : "同事 " + UserNo)
                                 + (Teaching.Count > 0
                                     ? "（" + string.Join("、", Teaching.Select(t => t.Grade + t.Subject)) + "）"
                                     : "");
    }

    /// <summary>一项成绩职务（备课组长 / 年级教学干事 / 教务干事）。</summary>
    public sealed class OrgRole
    {
        public int UserNo { get; init; }
        public string Name { get; init; } = "";
        public string Role { get; init; } = "";
        public string RoleLabel { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
        public string CreatedAt { get; init; } = "";
        public string Display => $"{RoleLabel} · {Name}" + (Grade.Length > 0 ? " · " + Grade : "")
                                 + (Subject.Length > 0 ? " · " + Subject : "");
    }

    /// <summary>组织总览里的一行（年级 / 科目 / 老师 / 班级共用）。</summary>
    public sealed class OverviewRow
    {
        public string Label { get; init; } = "";
        public int Exams { get; init; }
        public int Students { get; init; }
        public double Avg { get; init; }
        public double Rate { get; init; }
        public string Display => $"{Label} · {Exams} 场 · {Students} 人次 · 均分 {Avg:0.#} · 得分率 {Rate:0.#}%";
    }

    /// <summary>组织视角总览：按 年级 / 科目 / 班级 / 老师 汇总。</summary>
    public sealed class ScoreOverview
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string OrgName { get; init; } = "";
        public string AccessSummary { get; init; } = "";
        public int TotalExams { get; init; }
        public int TotalStudents { get; init; }
        public List<OverviewRow> Grades { get; init; } = [];
        public List<OverviewRow> Subjects { get; init; } = [];
        public List<OverviewRow> Teachers { get; init; } = [];
        public List<OverviewRow> Classes { get; init; } = [];
        public List<OverviewExamRow> Exams { get; init; } = [];

        public static ScoreOverview Fail(string error) => new() { Ok = false, Error = error };
    }

    public sealed class OverviewExamRow
    {
        public string ExamId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
        public string Date { get; init; } = "";
        public string OwnerName { get; init; } = "";
        public string ClassNames { get; init; } = "";
        public int Students { get; init; }
        public double Avg { get; init; }
        public double Rate { get; init; }
        public string Display =>
            $"{Date} · {Grade}{Subject} · {Name} · {OwnerName} · {Students} 人 · 均分 {Avg:0.#}（{Rate:0.#}%）";
    }

    /// <summary>上传成绩的结果。</summary>
    public sealed class CloudUpload
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        /// <summary>服务端实际使用的云端场次 Id（同一次考试被归并时与本机场次 Id 不同）。</summary>
        public string ExamId { get; init; } = "";
        public int Version { get; init; }
        public int StudentCount { get; init; }
        public string UpdatedAt { get; init; } = "";
        /// <summary>不在全校名册里的学生（只存了成绩，不会生成家长身份）。</summary>
        public int NotInRosterCount { get; init; }
        public List<string> NotInRoster { get; init; } = [];

        public static CloudUpload Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>一个学生的家长绑定情况。</summary>
    public sealed class StudentBinding
    {
        public string StudentKey { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public string ClassName { get; init; } = "";
        /// <summary>已经绑定了几位家长。</summary>
        public int Parents { get; init; }
        /// <summary>每个学生最多几位家长可查看（老师发码 + 家长邀请合计）。</summary>
        public int ParentLimit { get; init; } = 3;
        /// <summary>是否还有一个"已生成但没人用"的绑定码。</summary>
        public bool HasPendingCode { get; init; }
        /// <summary>这张待用码的明文（0013 起服务端存明文，可重复查看/补打，不会因为重开窗口而换码）。</summary>
        public string PendingCode { get; init; } = "";
        public string PendingExpiresAt { get; init; } = "";
        /// <summary>批量打印时是否勾选（仅界面状态，不持久化）；默认全选，老师通常想整班打印。</summary>
        public bool Selected { get; set; } = true;
        /// <summary>本次成绩上传后，是否有家长查看过（由 ParentViewsAsync 回填）。</summary>
        public bool Viewed { get; set; }
        /// <summary>最近一次家长查看时间（ISO）。</summary>
        public string LastViewAt { get; set; } = "";
        /// <summary>列表里显示的查看状态。</summary>
        public string ViewText => Parents <= 0 ? "—" : (Viewed ? "已看 " + ShortTime(LastViewAt) : "未看");

        private static string ShortTime(string iso)
        {
            if (iso.Length >= 16 && DateTime.TryParse(iso, out var dt)) return dt.ToString("MM-dd HH:mm");
            return "";
        }

        public string Display => Name.Length > 0 ? (No.Length > 0 ? $"{Name}（{No}）" : Name) : No;
        public string BindText => Parents > 0
            ? $"{Parents}/{ParentLimit} 位家长已绑定"
            : (HasPendingCode ? (PendingCode.Length > 0 ? $"待绑定 · {PendingCode}" : "待家长绑定（码已生成）") : "未发码");
        public bool IsFull => Parents >= ParentLimit;
    }

    /// <summary>家人共享里的一位家长（老师端显示完整手机号）。</summary>
    public sealed class FamilyMember
    {
        public int UserNo { get; init; }
        public string Name { get; init; } = "";
        public string PhoneMasked { get; init; } = "";
        public string CreatedAt { get; init; } = "";
        public bool IsMe { get; init; }
        public bool InvitedByMe { get; init; }
        public bool InvitedByTeacher { get; init; }

        public string Display => Name.Length > 0 ? Name : ("账号 " + UserNo);
        public string SourceText => InvitedByTeacher ? "老师发码" : (InvitedByMe ? "家长邀请" : "家人邀请");
        /// <summary>绑定时间（只到分钟）。</summary>
        public string CreatedText => CreatedAt.Length < 16 ? CreatedAt : CreatedAt[..16].Replace('T', ' ');
    }

    /// <summary>一个学生的绑定码（0013 起服务端存明文，可重复查看/补打；默认复用未使用的那张）。</summary>
    public sealed class BindCode
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Code { get; init; } = "";
        public string StudentKey { get; init; } = "";
        public string ExpiresAt { get; init; } = "";
        public string StudentName { get; init; } = "";
        public string StudentNo { get; init; } = "";
        public string ClassName { get; init; } = "";
        /// <summary>true = 复用了手上已有的码（没有换码）。</summary>
        public bool Reused { get; init; }

        public static BindCode Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>批量取码结果的一项（失败时 Code 为空、Error 有值）。</summary>
    public sealed class BindCodeBatchItem
    {
        public string StudentKey { get; init; } = "";
        public string Code { get; init; } = "";
        public string Error { get; init; } = "";
        public bool Reused { get; init; }
        public bool Ok => Code.Length > 0;
    }

    /// <summary>
    /// 上传一场考试的成绩（<b>整体覆盖</b>：重复上传 = 改分，云端版本号自增）。
    /// 只上传"已判分"的答卷，且只带 学号/姓名/总分/满分/逐题得分——答卷图片、切割方案一律不发。
    /// </summary>
    public static async Task<CloudUpload> UploadScoresAsync(SmallExamSession session, string? scopeClass = null,
        CancellationToken ct = default)
    {
        var rows = SmallExamScorePayload.Build(session);
        if (scopeClass is not null)
            rows = rows.Where(r => r.ClassName == scopeClass).ToList();
        // 全是“考生N”这类占位身份时不上传：否则会整体覆盖云端、家长端出现“考生12”。
        if (rows.Count == 0)
            return new CloudUpload { Ok = false, Error = "还没有确认考生身份（姓名/学号待确认的行不算），请先在列表里点「待确认」选对考生。" };
        var exam = new Dictionary<string, object?>
        {
            ["id"] = session.CloudExamKey,
            ["name"] = session.Name,
            ["grade"] = session.Grade,
            ["subject"] = session.Subject,
            ["term"] = session.Term,
            ["date"] = session.ExamDate?.ToString("yyyy-MM-dd") ?? "",
            ["classes"] = session.Classes.Select(c => c.Name).Where(n => n.Length > 0).ToList(),
            // org = 同校按职务/任教范围可见（默认）；self = 只给自己看
            ["visibility"] = session.ScoreVisibility == "self" ? "self" : "org",
            // 可选：挂到某个考试批次（月考/统考）
            ["group_id"] = session.GroupId ?? "",
            // 家长端「参考答案」：勾选才带答案；关掉时服务端会把云端那份清空
            ["show_answers"] = session.ParentShowAnswers,
        };
        if (session.ParentShowAnswers)
        {
            var answers = AnswerList(session);
            if (answers.Count > 0) exam["questions"] = answers;
        }
        // 分班上传：只替换这个班的成绩，另一个班已经传好的成绩不动（"" = 未分班）
        if (scopeClass is not null) exam["scope_class"] = scopeClass;
        var body = new
        {
            exam,
            students = rows.Select(r => new
            {
                class_id = r.ClassId,
                class_name = r.ClassName,
                no = r.No,
                name = r.Name,
                total = r.Total,
                full = r.Full,
                detail = r.Detail.Select(d => new
                {
                    q = d.No,
                    label = d.Kind,
                    score = d.Score,
                    max = d.Max,
                    note = "",
                }).ToList(),
            }).ToList(),
        };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathScoresUpload, body, ct);
        if (!ok) return CloudUpload.Fail(error);
        var misses = new List<string>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("not_in_roster", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var no = Str(e, "no");
                var nm = Str(e, "name");
                var cn = Str(e, "class_name");
                var text = (no.Length > 0 ? no + " " : "") + (nm.Length > 0 ? nm : "（未填姓名）");
                if (cn.Length > 0) text += "（" + cn + "）";
                misses.Add(text);
            }
        }
        return new CloudUpload
        {
            Ok = true,
            ExamId = Str(data, "exam_id"),
            Version = Int(data, "ver"),
            StudentCount = Int(data, "student_count"),
            UpdatedAt = Str(data, "updated_at"),
            NotInRosterCount = Int(data, "not_in_roster_count"),
            NotInRoster = misses,
        };
    }

    /// <summary>
    /// 整份参考答案（含解答题的演算过程），给家长端「参考答案」用。
    /// 没填答案的题不发，省流量也免得家长看到空白。
    /// </summary>
    private static List<object> AnswerList(SmallExamSession session)
    {
        var list = new List<object>();
        foreach (var q in session.Plan.AllQuestions)
        {
            var ans = (q.Answer ?? "").Trim();
            if (ans.Length == 0) continue;
            list.Add(new { no = q.No, kind = q.Kind, max = q.MaxScore, answer = ans });
        }
        return list;
    }

    /// <summary>本账号能看到的场次列表；可按 年级 / 科目 / 班级 / 老师 筛选（空 = 不过滤）。</summary>
    public static async Task<(bool Ok, string Error, List<CloudExam> Exams)> ListScoresAsync(
        string grade = "", string subject = "", string classId = "", int teacherNo = 0,
        CancellationToken ct = default)
    {
        var query = "";
        void Add(string key, string value)
        {
            if (value.Trim().Length == 0) return;
            query += (query.Length == 0 ? "?" : "&") + key + "=" + Uri.EscapeDataString(value.Trim());
        }
        Add("grade", grade);
        Add("subject", subject);
        Add("class_id", classId);
        if (teacherNo > 0) query += (query.Length == 0 ? "?" : "&") + "teacher_no=" + teacherNo;

        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(PathScoresList + query, ct);
        var list = new List<CloudExam>();
        if (!ok) return (false, error, list);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("exams", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var classIds = new List<string>();
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("class_ids", out var cids)
                    && cids.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in cids.EnumerateArray())
                        if (c.ValueKind == JsonValueKind.String) classIds.Add(c.GetString() ?? "");
                }
                list.Add(new CloudExam
                {
                    ExamId = Str(e, "exam_id"),
                    Name = Str(e, "name"),
                    Grade = Str(e, "grade"),
                    Subject = Str(e, "subject"),
                    Date = Str(e, "date"),
                    ClassNames = Str(e, "class_names"),
                    StudentCount = Int(e, "student_count"),
                    Version = Int(e, "ver"),
                    UpdatedAt = Str(e, "updated_at"),
                    OwnerUserNo = Int(e, "owner"),
                    OwnerName = Str(e, "owner_name"),
                    Mine = Bool(e, "mine"),
                    CanEdit = Bool(e, "can_edit"),
                    Access = Str(e, "access"),
                    ClassIds = classIds,
                    Full = Num(e, "full"),
                });
            }
        }
        return (true, "", list);
    }

    /// <summary>当前账号的成绩视角（学校 / 职务 / 任教 / 可筛选的班级与老师）。</summary>
    public static async Task<ScoreScope> ScopeAsync(CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/scores/scope", ct);
        if (!ok) return ScoreScope.Fail(error);
        var scope = new ScoreScope
        {
            Ok = true,
            UserNo = Int(data, "user_no"),
            OrgCode = Str(data, "org_code"),
            OrgName = Str(data, "org_name"),
            AccessSummary = Str(data, "access_summary"),
            CanManageRoles = Bool(data, "can_manage_roles"),
        };
        if (data.ValueKind != JsonValueKind.Object) return scope;

        if (data.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
            foreach (var r in roles.EnumerateArray())
                scope.Roles.Add(new OrgRole
                {
                    UserNo = Int(r, "user_no"), Name = Str(r, "name"), Role = Str(r, "role"),
                    RoleLabel = Str(r, "label"), Grade = Str(r, "grade"), Subject = Str(r, "subject"),
                });
        if (data.TryGetProperty("teaching", out var teach) && teach.ValueKind == JsonValueKind.Array)
            foreach (var t in teach.EnumerateArray())
                scope.Teaching.Add(new TeachingItem { Grade = Str(t, "grade"), Subject = Str(t, "subject") });
        scope.Classes.AddRange(ReadClasses(data, "classes"));
        scope.AllClasses.AddRange(ReadClasses(data, "all_classes"));
        if (data.TryGetProperty("teachers", out var teachers) && teachers.ValueKind == JsonValueKind.Array)
            foreach (var t in teachers.EnumerateArray())
            {
                var item = new ScopeTeacher { UserNo = Int(t, "user_no"), Name = Str(t, "name") };
                if (t.ValueKind == JsonValueKind.Object && t.TryGetProperty("teaching", out var tt)
                    && tt.ValueKind == JsonValueKind.Array)
                    foreach (var x in tt.EnumerateArray())
                        item.Teaching.Add(new TeachingItem { Grade = Str(x, "grade"), Subject = Str(x, "subject") });
                scope.Teachers.Add(item);
            }
        return scope;
    }

    private static List<ScopeClass> ReadClasses(JsonElement data, string name)
    {
        var list = new List<ScopeClass>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var arr)
            && arr.ValueKind == JsonValueKind.Array)
            foreach (var c in arr.EnumerateArray())
                list.Add(new ScopeClass
                {
                    ClassId = Str(c, "class_id"), ClassName = Str(c, "class_name"), Grade = Str(c, "grade"),
                });
        return list;
    }

    /// <summary>组织视角总览：按 年级 / 科目 / 班级 / 老师 汇总（只统计我能看到的场次）。</summary>
    public static async Task<ScoreOverview> OverviewAsync(string grade = "", string subject = "",
        CancellationToken ct = default)
    {
        var query = "";
        if (grade.Trim().Length > 0) query = "?grade=" + Uri.EscapeDataString(grade.Trim());
        if (subject.Trim().Length > 0)
            query += (query.Length == 0 ? "?" : "&") + "subject=" + Uri.EscapeDataString(subject.Trim());
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/scores/overview" + query, ct);
        if (!ok) return ScoreOverview.Fail(error);
        var total = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("total", out var tv) ? tv : default;
        var ov = new ScoreOverview
        {
            Ok = true,
            OrgName = Str(data, "org_name"),
            AccessSummary = Str(data, "access_summary"),
            TotalExams = Int(total, "exams"),
            TotalStudents = Int(total, "students"),
        };
        ReadOverviewRows(data, "grades", "grade", "grade", ov.Grades);
        ReadOverviewRows(data, "subjects", "subject", "subject", ov.Subjects);
        ReadOverviewRows(data, "teachers", "name", "name", ov.Teachers);
        ReadOverviewRows(data, "classes", "class_name", "class_name", ov.Classes);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("exams", out var exams)
            && exams.ValueKind == JsonValueKind.Array)
            foreach (var e in exams.EnumerateArray())
                ov.Exams.Add(new OverviewExamRow
                {
                    ExamId = Str(e, "exam_id"), Name = Str(e, "name"), Grade = Str(e, "grade"),
                    Subject = Str(e, "subject"), Date = Str(e, "date"), OwnerName = Str(e, "owner_name"),
                    ClassNames = Str(e, "class_names"), Students = Int(e, "students"),
                    Avg = Num(e, "avg"), Rate = Num(e, "rate"),
                });
        return ov;
    }

    private static void ReadOverviewRows(JsonElement data, string arrayName, string labelKey,
        string fallback, List<OverviewRow> target)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(arrayName, out var arr)
            || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var it in arr.EnumerateArray())
        {
            var label = Str(it, labelKey);
            if (label.Length == 0) label = Str(it, fallback);
            target.Add(new OverviewRow
            {
                Label = label.Length > 0 ? label : "未填",
                Exams = Int(it, "exams"), Students = Int(it, "students"),
                Avg = Num(it, "avg"), Rate = Num(it, "rate"),
            });
        }
    }

    /// <summary>本校成绩职务一览（含老师名单与任教组合）。</summary>
    public static async Task<(bool Ok, string Error, List<OrgRole> Items, List<ScopeTeacher> Teachers,
        bool CanManage)> RolesAsync(CancellationToken ct = default)
    {
        var items = new List<OrgRole>();
        var teachers = new List<ScopeTeacher>();
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/org/roles", ct);
        if (!ok) return (false, error, items, teachers, false);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
            foreach (var r in arr.EnumerateArray())
                items.Add(new OrgRole
                {
                    UserNo = Int(r, "user_no"), Name = Str(r, "name"), Role = Str(r, "role"),
                    RoleLabel = Str(r, "role_label"), Grade = Str(r, "grade"),
                    Subject = Str(r, "subject"), CreatedAt = Str(r, "created_at"),
                });
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("teachers", out var tarr)
            && tarr.ValueKind == JsonValueKind.Array)
            foreach (var t in tarr.EnumerateArray())
            {
                var item = new ScopeTeacher { UserNo = Int(t, "user_no"), Name = Str(t, "name") };
                if (t.ValueKind == JsonValueKind.Object && t.TryGetProperty("teaching", out var tt)
                    && tt.ValueKind == JsonValueKind.Array)
                    foreach (var x in tt.EnumerateArray())
                        item.Teaching.Add(new TeachingItem { Grade = Str(x, "grade"), Subject = Str(x, "subject") });
                teachers.Add(item);
            }
        return (true, "", items, teachers, Bool(data, "can_manage"));
    }

    /// <summary>授予/收回成绩职务（只有学校管理员或教务干事能调用）。</summary>
    public static async Task<(bool Ok, string Error)> GrantRoleAsync(
        int userNo, string role, string grade, string subject, bool revoke, CancellationToken ct = default)
    {
        var body = new
        {
            user_no = userNo, role, grade, subject,
            action = revoke ? "revoke" : "grant",
        };
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync("/nova/org/roles/grant", body, ct);
        return (ok, error);
    }

    // ═══════════════════ 考试批次（月考 / 统考）总分表 ═══════════════════

    /// <summary>一个考试批次（月考 / 统考）：同一次考试的各科场次合在一起看总分。</summary>
    public sealed class ExamGroup
    {
        public string GroupId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Term { get; init; } = "";
        public string Date { get; init; } = "";
        public string Note { get; init; } = "";
        public int CreatedBy { get; init; }
        public bool CanManage { get; init; }
        public List<string> Subjects { get; init; } = [];
        public int Exams { get; init; }
        public int Classes { get; init; }
        public bool Existed { get; init; }

        public override string ToString() =>
            $"{Name} · {Grade} · {(Date.Length > 0 ? Date : "未填日期")}"
            + $" · {Exams} 场" + (Subjects.Count > 0 ? "（" + string.Join("、", Subjects) + "）" : "")
            + (Classes > 0 ? $" · {Classes} 个班" : "");
    }

    public sealed class GroupSubject
    {
        public string Subject { get; init; } = "";
        public int Exams { get; init; }
        public double Full { get; init; }
        public List<int> Owners { get; init; } = [];
    }

    /// <summary>总分表里的一行：一名学生的各科与总分。</summary>
    public sealed class GroupStudent
    {
        public string StudentKey { get; init; } = "";
        public string ClassId { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public Dictionary<string, double?> Subjects { get; init; } = new();
        public double Total { get; init; }
        public double Full { get; init; }
        public double Rate { get; init; }
        public List<string> Missing { get; init; } = [];
        public bool Complete { get; init; }
        public int ClassRank { get; init; }
        public int ClassCount { get; init; }
        public int GradeRank { get; init; }
        public int GradeCount { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string TotalText => $"{Total:0.#}";
        [System.Text.Json.Serialization.JsonIgnore]
        public string RateText => Full > 0 ? $"{Rate:0.#}%" : "—";
        [System.Text.Json.Serialization.JsonIgnore]
        public string RankText => $"班内 {ClassRank}/{ClassCount} · 年级 {GradeRank}/{GradeCount}"
                                  + (Complete ? "" : " · 缺" + string.Join("、", Missing));
        public double ScoreOf(string subject) =>
            Subjects.TryGetValue(subject, out var v) && v.HasValue ? v.Value : double.NaN;
    }

    public sealed class GroupClassStat
    {
        public string ClassName { get; init; } = "";
        public string ClassId { get; init; } = "";
        public int Count { get; init; }
        public int Complete { get; init; }
        public int Incomplete { get; init; }
        public double Avg { get; init; }
        public double Full { get; init; }
        public double Rate { get; init; }
        public double Max { get; init; }
        public double Min { get; init; }
        public string Display => $"{ClassName} · {Count} 人 · 均分 {Avg:0.#}" +
                                 (Incomplete > 0 ? $" · {Incomplete} 人缺科" : "");
    }

    /// <summary>批次总分表（含各科列、名次与汇总）。</summary>
    public sealed class ExamGroupTable
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public ExamGroup? Group { get; init; }
        public List<GroupSubject> Subjects { get; init; } = [];
        public List<GroupStudent> Students { get; init; } = [];
        public List<GroupClassStat> Classes { get; init; } = [];
        public int Count { get; init; }
        public int CompleteCount { get; init; }
        public double Avg { get; init; }
        public double Full { get; init; }
        public double Rate { get; init; }
        public string Sort { get; init; } = "total";
        /// <summary>true = 能看全年级每生明细；false = 只返回本人班级。</summary>
        public bool FullRows { get; init; }
        public bool CanManage { get; init; }
        public List<string> HiddenSubjects { get; init; } = [];

        [System.Text.Json.Serialization.JsonIgnore]
        public List<string> SubjectNames => Subjects.Select(s => s.Subject).ToList();
        public static ExamGroupTable Fail(string error) => new() { Ok = false, Error = error };
    }

    private static ExamGroup ReadGroup(JsonElement el)
    {
        var g = new ExamGroup
        {
            GroupId = Str(el, "group_id"), Name = Str(el, "name"), Grade = Str(el, "grade"),
            Term = Str(el, "term"), Date = Str(el, "date"), Note = Str(el, "note"),
            CreatedBy = Int(el, "created_by"), CanManage = Bool(el, "can_manage"),
            Exams = Int(el, "exams"), Classes = Int(el, "classes"), Existed = Bool(el, "existed"),
        };
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("subjects", out var sub)
            && sub.ValueKind == JsonValueKind.Array)
            foreach (var s in sub.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String) g.Subjects.Add(s.GetString() ?? "");
        return g;
    }

    /// <summary>我能看到的考试批次 + 可选年级 + 是否能建。</summary>
    public static async Task<(bool Ok, string Error, List<ExamGroup> Groups, List<string> Grades, bool CanCreate)>
        GroupsAsync(CancellationToken ct = default)
    {
        var groups = new List<ExamGroup>();
        var grades = new List<string>();
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/scores/groups", ct);
        if (!ok) return (false, error, groups, grades, false);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("groups", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
            foreach (var g in arr.EnumerateArray()) groups.Add(ReadGroup(g));
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("grades", out var ga)
            && ga.ValueKind == JsonValueKind.Array)
            foreach (var g in ga.EnumerateArray())
                if (g.ValueKind == JsonValueKind.String) grades.Add(g.GetString() ?? "");
        return (true, "", groups, grades, Bool(data, "can_create"));
    }

    /// <summary>建批次（教务干事 / 年级教学干事 / 学校管理员）。同名同年级同日期会返回已有的。</summary>
    public static async Task<(bool Ok, string Error, ExamGroup? Group)> CreateGroupAsync(
        string name, string grade, string term, string date, string note, CancellationToken ct = default)
    {
        var body = new { name, grade, term, date, note };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync("/nova/scores/groups/create", body, ct);
        if (!ok) return (false, error, null);
        var el = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("group", out var g) ? g : default;
        return (true, "", ReadGroup(el));
    }

    /// <summary>把自己的某场成绩挂进批次（认领科目）。</summary>
    public static async Task<(bool Ok, string Error)> JoinGroupAsync(
        string groupId, string examId, CancellationToken ct = default)
    {
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/scores/groups/join", new { group_id = groupId, exam_id = examId }, ct);
        return (ok, error);
    }

    public static async Task<(bool Ok, string Error)> LeaveGroupAsync(
        string groupId, string examId, CancellationToken ct = default)
    {
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/scores/groups/leave", new { group_id = groupId, exam_id = examId }, ct);
        return (ok, error);
    }

    public static async Task<(bool Ok, string Error)> DeleteGroupAsync(
        string groupId, CancellationToken ct = default)
    {
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/scores/groups/delete", new { group_id = groupId }, ct);
        return (ok, error);
    }

    /// <summary>批次总分表：各科 + 总分 + 班内/年级名次（只含我能看到的科目与班级）。</summary>
    public static async Task<ExamGroupTable> GroupTableAsync(string groupId, string sort = "total",
        string order = "desc", string tie = "", CancellationToken ct = default)
    {
        var query = "?group_id=" + Uri.EscapeDataString(groupId ?? "");
        if (sort.Trim().Length > 0) query += "&sort=" + Uri.EscapeDataString(sort.Trim());
        if (order.Trim().Length > 0) query += "&order=" + Uri.EscapeDataString(order.Trim());
        if (tie.Trim().Length > 0) query += "&tie=" + Uri.EscapeDataString(tie.Trim());
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/scores/groups/table" + query, ct);
        if (!ok) return ExamGroupTable.Fail(error);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return ExamGroupTable.Fail(Str(data, "error"));

        var overall = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("overall", out var ov) ? ov : default;
        var table = new ExamGroupTable
        {
            Ok = true,
            Group = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("group", out var g) ? ReadGroup(g) : null,
            Sort = Str(data, "sort").Length > 0 ? Str(data, "sort") : "total",
            FullRows = Bool(data, "full_rows"),
            CanManage = Bool(data, "can_manage"),
            Count = Int(overall, "count"),
            CompleteCount = Int(overall, "complete"),
            Avg = Num(overall, "avg"),
            Full = Num(overall, "full"),
            Rate = Num(overall, "rate"),
        };
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("hidden_subjects", out var hs)
            && hs.ValueKind == JsonValueKind.Array)
            foreach (var s in hs.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String) table.HiddenSubjects.Add(s.GetString() ?? "");

        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("subjects", out var subs)
            && subs.ValueKind == JsonValueKind.Array)
            foreach (var s in subs.EnumerateArray())
            {
                var item = new GroupSubject
                {
                    Subject = Str(s, "subject"), Exams = Int(s, "exams"), Full = Num(s, "full"),
                };
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("owners", out var ow)
                    && ow.ValueKind == JsonValueKind.Array)
                    foreach (var o in ow.EnumerateArray())
                        if (o.TryGetInt32(out var n)) item.Owners.Add(n);
                table.Subjects.Add(item);
            }

        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("students", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
            foreach (var s in arr.EnumerateArray())
            {
                var row = new GroupStudent
                {
                    StudentKey = Str(s, "student_key"), ClassId = Str(s, "class_id"),
                    ClassName = Str(s, "class_name"), No = Str(s, "no"), Name = Str(s, "name"),
                    Total = Num(s, "total"), Full = Num(s, "full"), Rate = Num(s, "rate"),
                    Complete = Bool(s, "complete"),
                    ClassRank = Int(s, "class_rank"), ClassCount = Int(s, "class_count"),
                    GradeRank = Int(s, "grade_rank"), GradeCount = Int(s, "grade_count"),
                };
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("subjects", out var sj)
                    && sj.ValueKind == JsonValueKind.Object)
                    foreach (var p in sj.EnumerateObject())
                        row.Subjects[p.Name] = p.Value.ValueKind == JsonValueKind.Number
                            ? p.Value.GetDouble() : null;
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("missing", out var mi)
                    && mi.ValueKind == JsonValueKind.Array)
                    foreach (var m in mi.EnumerateArray())
                        if (m.ValueKind == JsonValueKind.String) row.Missing.Add(m.GetString() ?? "");
                table.Students.Add(row);
            }

        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classes", out var cs)
            && cs.ValueKind == JsonValueKind.Array)
            foreach (var c in cs.EnumerateArray())
                table.Classes.Add(new GroupClassStat
                {
                    ClassName = Str(c, "class_name"), ClassId = Str(c, "class_id"),
                    Count = Int(c, "count"), Complete = Int(c, "complete"), Incomplete = Int(c, "incomplete"),
                    Avg = Num(c, "avg"), Full = Num(c, "full"), Rate = Num(c, "rate"),
                    Max = Num(c, "max"), Min = Num(c, "min"),
                });
        return table;
    }

    // ═══════════════════════ 成绩看板（老师） ═══════════════════════

    /// <summary>一题的云端判分结果。</summary>
    public sealed class ScoreQuestion
    {
        public string No { get; init; } = "";
        public string Label { get; init; } = "";
        public double Score { get; init; }
        public double Max { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public double Rate => Max > 0 ? System.Math.Round(Score / Max * 100, 1) : 0;
        public string Text => $"{No} 题  {Score:0.#}/{Max:0.#}（{Rate:0.#}%）";
    }

    /// <summary>一名学生在某场考试里的成绩。</summary>
    public sealed class ExamStudent
    {
        public string StudentKey { get; init; } = "";
        /// <summary>本机学生 key：批改图按它存（校级 key 用于历次成绩/家长绑定）。</summary>
        public string ScoreKey { get; init; } = "";
        public string ClassId { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public double Total { get; init; }
        public double Full { get; init; }
        public int Rank { get; init; }
        public int ClassCount { get; init; }
        /// <summary>这条成绩所属的场次（同一次考试可能由多台电脑分别上传，批改图要按它取）。</summary>
        public string ExamId { get; init; } = "";
        /// <summary>云端已存档的批改图页码（空 = 没有批改图）。</summary>
        public List<int> ArchivePages { get; init; } = [];
        /// <summary>本场同年级名次（并列同名次）。</summary>
        public int GradeRank { get; init; }
        public int GradeCount { get; init; }
        public List<ScoreQuestion> Detail { get; init; } = [];
        [System.Text.Json.Serialization.JsonIgnore]
        public double Rate => Full > 0 ? System.Math.Round(Total / Full * 100, 1) : 0;
        [System.Text.Json.Serialization.JsonIgnore]
        public string Display => $"{Name}{(No.Length > 0 ? $"（{No}）" : "")}";
        [System.Text.Json.Serialization.JsonIgnore]
        public string Summary => $"{Total:0.#}/{Full:0.#} · 得分率 {Rate:0.#}% · 班内第 {Rank}/{ClassCount}";
    }

    /// <summary>班级宏观统计。</summary>
    public sealed class ExamClassStat
    {
        public string ClassName { get; init; } = "";
        public int Count { get; init; }
        public double Avg { get; init; }
        public double Rate { get; init; }
        public double Max { get; init; }
        public double Min { get; init; }
        public double PassRate { get; init; }
        public double ExcellentRate { get; init; }
        public string Display =>
            $"{ClassName} · {Count} 人 · 均分 {Avg:0.#} · 得分率 {Rate:0.#}% · 及格 {PassRate:0.#}% · 优秀 {ExcellentRate:0.#}%";
    }

    /// <summary>全卷逐题得分率。</summary>
    public sealed class ExamQuestionStat
    {
        public string No { get; init; } = "";
        public string Label { get; init; } = "";
        public double Max { get; init; }
        public double Avg { get; init; }
        public double Rate { get; init; }
        public string Display => $"第 {No} 题 · 均分 {Avg:0.#}/{Max:0.#} · 得分率 {Rate:0.#}%";
    }

    /// <summary>一场考试的完整看板。</summary>
    public sealed class ExamDetail
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public CloudExam? Exam { get; init; }
        public List<ExamStudent> Students { get; init; } = [];
        public List<ExamClassStat> Classes { get; init; } = [];
        public List<ExamQuestionStat> Questions { get; init; } = [];
        public double OverallAvg { get; init; }
        public double OverallFull { get; init; }
        public double OverallRate { get; init; }
        public List<string> Suggestions { get; init; } = [];
        /// <summary>owner / school / grade / lead / subject。</summary>
        public string Access { get; init; } = "";
        public bool CanEdit { get; init; }
        /// <summary>true = 只是同年级同科目的任课老师：只返回自己班的每生明细。</summary>
        public bool DetailLimited { get; init; }
        public List<string> MyClasses { get; init; } = [];
        /// <summary>服务端实际生效的排序键（total/rate/no/name/class）。</summary>
        public string Sort { get; init; } = "total";
        /// <summary>名次范围：exam = 本场同年级。</summary>
        public string RankScope { get; init; } = "exam";
        /// <summary>本场云端已存档的批改图张数（0 = 没有，不显示入口）。</summary>
        public int ArchiveCount { get; init; }
        /// <summary>合并了几场（同一次考试在两台电脑分别上传时会自动合并）。</summary>
        public int Merged { get; init; } = 1;
        public static ExamDetail Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>一名学生的历次考试。</summary>
    public sealed class StudentHistory
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string StudentName { get; init; } = "";
        public string StudentNo { get; init; } = "";
        public double? Trend { get; init; }
        public List<string> Suggestions { get; init; } = [];
        public List<HistoryExam> Exams { get; init; } = [];
        public static StudentHistory Fail(string error) => new() { Ok = false, Error = error };
    }

    public sealed class HistoryExam
    {
        public string ExamId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Subject { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Date { get; init; } = "";
        public string ClassName { get; init; } = "";
        public double Total { get; init; }
        public double Full { get; init; }
        public double Rate { get; init; }
        public List<ScoreQuestion> Detail { get; init; } = [];
        public string Display => $"{Date} {Name} · {Total:0.#}/{Full:0.#}（{Rate:0.#}%）";
    }

    private static double Num(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;

    private static List<ScoreQuestion> ReadDetail(JsonElement el)
    {
        var list = new List<ScoreQuestion>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("detail", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in arr.EnumerateArray())
                list.Add(new ScoreQuestion
                {
                    No = Str(d, "q"), Label = Str(d, "label"),
                    Score = Num(d, "score"), Max = Num(d, "max"),
                });
        }
        return list;
    }

    private static readonly System.Net.Http.HttpClient Http = CampusTls.CreateHttpClient(TimeSpan.FromSeconds(30));

    /// <summary>
    /// 取一张云端批改图的原始字节（本机没有存档时用）。
    /// 权限由服务端按职务/任教范围再校验一次；失败返回 null。
    /// </summary>
    public static async Task<byte[]?> ArchiveImageBytesAsync(
        string examId, string studentKey, int page, CancellationToken ct = default)
    {
        var baseUrl = CampusAuth.Shared.ServerBase;
        if (baseUrl.Length == 0 || !CampusAuth.Shared.IsLoggedIn) return null;
        if (examId.Length == 0 || studentKey.Length == 0 || page < 1) return null;
        var url = baseUrl.TrimEnd('/')
                  + "/api/nova/exam/archive/image?exam_id=" + Uri.EscapeDataString(examId)
                  + "&student_key=" + Uri.EscapeDataString(studentKey)
                  + "&page=" + page
                  + "&token=" + Uri.EscapeDataString(CampusAuth.Shared.Token);
        try
        {
            var bytes = await Http.GetByteArrayAsync(url, ct);
            return bytes is { Length: > 256 } ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>老师侧：一场考试的完整看板（班级统计 / 逐题得分率 / 每生明细 / 建议）。</summary>
    public static async Task<ExamDetail> ExamDetailAsync(string examId, CancellationToken ct = default)
    {
        var path = "/nova/scores/exam_detail?exam_id=" + Uri.EscapeDataString(examId ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        if (!ok) return ExamDetail.Fail(error);
        var students = new List<ExamStudent>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("students", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var pages = new List<int>();
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("archive_pages", out var pg)
                    && pg.ValueKind == JsonValueKind.Array)
                    foreach (var p in pg.EnumerateArray())
                        if (p.TryGetInt32(out var pageNo)) pages.Add(pageNo);
                students.Add(new ExamStudent
                {
                    StudentKey = Str(e, "student_key"), ScoreKey = Str(e, "score_key"),
                    ExamId = Str(e, "exam_id"),
                    ClassId = Str(e, "class_id"), ClassName = Str(e, "class_name"),
                    No = Str(e, "no"), Name = Str(e, "name"),
                    Total = Num(e, "total"), Full = Num(e, "full"),
                    Rank = Int(e, "rank"), ClassCount = Int(e, "class_count"),
                    GradeRank = Int(e, "grade_rank"), GradeCount = Int(e, "grade_count"),
                    ArchivePages = pages,
                    Detail = ReadDetail(e),
                });
            }
        }
        var classes = new List<ExamClassStat>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classes", out var carr)
            && carr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in carr.EnumerateArray())
                classes.Add(new ExamClassStat
                {
                    ClassName = Str(e, "class_name"), Count = Int(e, "count"),
                    Avg = Num(e, "avg"), Rate = Num(e, "rate"), Max = Num(e, "max"), Min = Num(e, "min"),
                    PassRate = Num(e, "pass_rate"), ExcellentRate = Num(e, "excellent_rate"),
                });
        }
        var questions = new List<ExamQuestionStat>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("questions", out var qarr)
            && qarr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in qarr.EnumerateArray())
                questions.Add(new ExamQuestionStat
                {
                    No = Str(e, "no"), Label = Str(e, "label"),
                    Max = Num(e, "max"), Avg = Num(e, "avg"), Rate = Num(e, "rate"),
                });
        }
        var suggestions = new List<string>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("suggestions", out var sarr)
            && sarr.ValueKind == JsonValueKind.Array)
            foreach (var s in sarr.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String) suggestions.Add(s.GetString() ?? "");
        var examEl = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("exam", out var ee) ? ee : default;
        var overall = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("overall", out var ov) ? ov : default;
        var myClasses = new List<string>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("my_classes", out var mc)
            && mc.ValueKind == JsonValueKind.Array)
            foreach (var x in mc.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) myClasses.Add(x.GetString() ?? "");
        return new ExamDetail
        {
            Ok = true,
            Exam = new CloudExam
            {
                ExamId = Str(examEl, "exam_id"), Name = Str(examEl, "name"), Grade = Str(examEl, "grade"),
                Subject = Str(examEl, "subject"), Date = Str(examEl, "date"),
                ClassNames = Str(examEl, "class_names"), StudentCount = Int(examEl, "student_count"),
                Version = Int(examEl, "ver"), UpdatedAt = Str(examEl, "updated_at"),
                OwnerUserNo = Int(examEl, "owner"), OwnerName = Str(examEl, "owner_name"),
                Mine = Bool(examEl, "mine"), CanEdit = Bool(examEl, "can_edit"),
                Full = Num(examEl, "full"),
            },
            Students = students, Classes = classes, Questions = questions,
            OverallAvg = Num(overall, "avg"), OverallFull = Num(overall, "full"), OverallRate = Num(overall, "rate"),
            Suggestions = suggestions,
            Access = Str(data, "access"), CanEdit = Bool(data, "can_edit"),
            DetailLimited = Bool(data, "detail_limited"), MyClasses = myClasses,
            Sort = Str(data, "sort").Length > 0 ? Str(data, "sort") : "total",
            RankScope = Str(data, "rank_scope").Length > 0 ? Str(data, "rank_scope") : "exam",
            ArchiveCount = Int(data, "archive_count"),
            Merged = Math.Max(1, Int(examEl, "merged")),
        };
    }

    /// <summary>老师侧：某个学生的历次考试 + 趋势建议。</summary>
    public static async Task<StudentHistory> StudentHistoryAsync(string studentKey, CancellationToken ct = default)
    {
        var path = "/nova/scores/history?student_key=" + Uri.EscapeDataString(studentKey ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        if (!ok) return StudentHistory.Fail(error);
        var stu = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("student", out var s) ? s : default;
        var exams = new List<HistoryExam>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("exams", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
                exams.Add(new HistoryExam
                {
                    ExamId = Str(e, "exam_id"), Name = Str(e, "name"), Subject = Str(e, "subject"),
                    Grade = Str(e, "grade"), Date = Str(e, "date"), ClassName = Str(e, "class_name"),
                    Total = Num(e, "total"), Full = Num(e, "full"), Rate = Num(e, "rate"),
                    Detail = ReadDetail(e),
                });
        }
        var suggestions = new List<string>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("suggestions", out var sarr)
            && sarr.ValueKind == JsonValueKind.Array)
            foreach (var x in sarr.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) suggestions.Add(x.GetString() ?? "");
        double? trend = null;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("trend", out var tv)
            && tv.ValueKind == JsonValueKind.Number && tv.TryGetDouble(out var td))
            trend = td;
        return new StudentHistory
        {
            Ok = true, StudentName = Str(stu, "name"), StudentNo = Str(stu, "no"),
            Trend = trend, Suggestions = suggestions, Exams = exams,
        };
    }

    // ═══════════════════════ 批改图存档 ═══════════════════════

    /// <summary>已存档的批改图（老师侧看数量与体积）。</summary>
    public sealed class ArchiveList
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public int Count { get; init; }
        public long Bytes { get; init; }
        public static ArchiveList Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>上传一张压缩后的批改图（JPEG base64，单张 ≤900KB）。reset=true 时先清空该场次云端旧图。</summary>
    public static async Task<(bool Ok, string Error)> UploadArchiveImageAsync(
        string examId, string classId, string className, string no, string name, int pageNo,
        string jpegBase64, int width, int height, bool reset = false, string? scopeClass = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["exam_id"] = examId,
            ["class_id"] = classId,
            ["class_name"] = className,
            ["no"] = no,
            ["name"] = name,
            ["page_no"] = pageNo,
            ["width"] = width,
            ["height"] = height,
            ["reset"] = reset,
            ["data"] = jpegBase64,
        };
        // 分班上传：reset 只清这个班的旧图（"" = 未分班）
        if (scopeClass is not null) body["scope_class"] = scopeClass;
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync("/nova/exam/archive/upload", body, ct);
        return (ok, error);
    }

    /// <summary>查某场次已存档的批改图数量与总体积。</summary>
    public static async Task<ArchiveList> ArchiveListAsync(string examId, CancellationToken ct = default)
    {
        var path = "/nova/exam/archive/list?exam_id=" + Uri.EscapeDataString(examId ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        if (!ok) return ArchiveList.Fail(error);
        return new ArchiveList { Ok = true, Count = Int(data, "count"), Bytes = (long)Num(data, "bytes") };
    }

    /// <summary>某个场次里每个学生的家长绑定情况。</summary>
    public static async Task<(bool Ok, string Error, List<StudentBinding> Items)> BindingAsync(
        string examId, CancellationToken ct = default)
    {
        var path = PathBindings + "?exam_id=" + Uri.EscapeDataString(examId ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        var items = new List<StudentBinding>();
        if (!ok) return (false, error, items);
        // 服务端给出「每个学生最多几位家长」，列表直接显示 N/上限
        var limit = Int(data, "parent_limit");
        if (limit <= 0) limit = 3;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                items.Add(new StudentBinding
                {
                    StudentKey = Str(e, "student_key"),
                    No = Str(e, "no"),
                    Name = Str(e, "name"),
                    ClassName = Str(e, "class_name"),
                    Parents = Int(e, "parents"),
                    ParentLimit = limit,
                    HasPendingCode = Int(e, "pending_codes") > 0,
                    PendingCode = Str(e, "pending_code"),
                    PendingExpiresAt = Str(e, "pending_expires_at"),
                });
            }
        }
        return (true, "", items);
    }

    /// <summary>某场次里一位学生的家长查看情况。</summary>
    public sealed class ParentViewStat
    {
        public string StudentKey { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string LastViewAt { get; init; } = "";
        public int Views { get; init; }
        public bool Viewed { get; init; }
    }

    /// <summary>
    /// 某场次每个学生的「家长已看 / 未看」统计。口径：本次成绩上传之后，
    /// 是否有任意一位绑定家长打开过这个孩子的成绩页；重新上传成绩后自动归零。
    /// </summary>
    public static async Task<(bool Ok, string Error, List<ParentViewStat> Items)>
        ParentViewsAsync(string examId, CancellationToken ct = default)
    {
        var path = "/nova/scores/parent_views?exam_id=" + Uri.EscapeDataString(examId ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        var items = new List<ParentViewStat>();
        if (!ok) return (false, error, items);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                items.Add(new ParentViewStat
                {
                    StudentKey = Str(e, "student_key"),
                    No = Str(e, "no"),
                    Name = Str(e, "name"),
                    ClassName = Str(e, "class_name"),
                    LastViewAt = Str(e, "last_view_at"),
                    Views = Int(e, "views"),
                    Viewed = Bool(e, "viewed"),
                });
            }
        }
        return (true, "", items);
    }

    /// <summary>「班级家长管理」里的一个学生（不依赖某场考试，按班级名册算）。</summary>
    public sealed class ParentClassStudent
    {
        public string StudentKey { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public string ClassName { get; init; } = "";
        public int Parents { get; init; }
        public int ParentLimit { get; init; } = 3;
        public string PendingCode { get; init; } = "";
        public string PendingExpiresAt { get; init; } = "";
        public string LastViewAt { get; set; } = "";
        public int Views { get; set; }
        /// <summary>批量打印/导出时是否勾选（仅界面状态）。</summary>
        public bool Selected { get; set; } = true;

        public string Display => Name.Length > 0 ? (No.Length > 0 ? $"{Name}（{No}）" : Name) : No;
        public bool Viewed => ParsedView is not null;
        public DateTime? ParsedView => LastViewAt.Length >= 16 && DateTime.TryParse(LastViewAt, out var d) ? d : null;
        public string ViewText => ParsedView is { } d ? "已看 " + d.ToString("MM-dd HH:mm") : "从未查看";
        public string BindText => Parents > 0
            ? $"{Parents}/{ParentLimit} 位家长已绑定"
            : (PendingCode.Length > 0 ? $"待家长绑定 · {PendingCode}" : "未发码");
    }

    /// <summary>「班级家长管理」里的一个班。</summary>
    public sealed class ParentClass
    {
        public string ClassId { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string Grade { get; init; } = "";
        public int Total { get; init; }
        public int Bound { get; init; }
        public int Unbound { get; init; }
        public int Pending { get; init; }
        public List<ParentClassStudent> Students { get; init; } = [];

        public string Display => $"{(Grade.Length > 0 ? Grade + " · " : "")}{ClassName}"
                                 + $"（{Total} 人 · 已绑 {Bound}）";
    }

    /// <summary>按班级名册统计家长绑定（不依赖考试）：缺考的学生也在名单里。</summary>
    public sealed class ParentOverview
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public int ParentLimit { get; init; } = 3;
        public int TotalStudents { get; init; }
        public int Bound { get; init; }
        public int Unbound { get; init; }
        public int Pending { get; init; }
        public bool FromRoster { get; init; }
        public List<ParentClass> Classes { get; init; } = [];

        public static ParentOverview Fail(string error) => new() { Ok = false, Error = error };
    }

    /// <summary>
    /// 老师侧「家长管理」：按班级名册（不是某一场考试）列出每个学生的家长绑定、
    /// 待用绑定码、最近查看时间。缺考的学生也能在这里发码/解绑。
    /// </summary>
    public static async Task<ParentOverview> ParentOverviewAsync(CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/scores/parent_overview", ct);
        if (!ok) return ParentOverview.Fail(error);
        var limit = Int(data, "parent_limit");
        if (limit <= 0) limit = 3;
        var classes = new List<ParentClass>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classes", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                var students = new List<ParentClassStudent>();
                if (c.TryGetProperty("students", out var stuArr) && stuArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in stuArr.EnumerateArray())
                    {
                        students.Add(new ParentClassStudent
                        {
                            StudentKey = Str(e, "student_key"),
                            No = Str(e, "no"),
                            Name = Str(e, "name"),
                            ClassName = Str(e, "class_name"),
                            Parents = Int(e, "parents"),
                            ParentLimit = limit,
                            PendingCode = Str(e, "pending_code"),
                            PendingExpiresAt = Str(e, "pending_expires_at"),
                            LastViewAt = Str(e, "last_view_at"),
                            Views = Int(e, "views"),
                        });
                    }
                }
                classes.Add(new ParentClass
                {
                    ClassId = Str(c, "class_id"),
                    ClassName = Str(c, "class_name"),
                    Grade = Str(c, "grade"),
                    Total = Int(c, "total"),
                    Bound = Int(c, "bound"),
                    Unbound = Int(c, "unbound"),
                    Pending = Int(c, "pending"),
                    Students = students,
                });
            }
        }
        var totals = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("totals", out var t) ? t : default;
        return new ParentOverview
        {
            Ok = true,
            ParentLimit = limit,
            TotalStudents = Int(totals, "students"),
            Bound = Int(totals, "bound"),
            Unbound = Int(totals, "unbound"),
            Pending = Int(totals, "pending"),
            FromRoster = Bool(data, "from_roster"),
            Classes = classes,
        };
    }

    /// <summary>
    /// 老师查看某个学生已绑定的家长（家人共享）。显示完整手机号；
    /// 每生最多 3 个账号（老师发码 + 家长邀请合计）。
    /// </summary>
    public static async Task<(bool Ok, string Error, List<FamilyMember> Items, int Used, int Limit)>
        FamilyAsync(string studentKey, CancellationToken ct = default)
    {
        var path = PathFamily + "?student_key=" + Uri.EscapeDataString(studentKey ?? "");
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(path, ct);
        var items = new List<FamilyMember>();
        if (!ok) return (false, error, items, 0, 3);
        var limit = Int(data, "limit");
        if (limit <= 0) limit = 3;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("members", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                items.Add(new FamilyMember
                {
                    UserNo = Int(e, "user_no"),
                    Name = Str(e, "name"),
                    PhoneMasked = Str(e, "phone_masked"),
                    CreatedAt = Str(e, "created_at"),
                    IsMe = Bool(e, "is_me"),
                    InvitedByMe = Bool(e, "invited_by_me"),
                    InvitedByTeacher = Bool(e, "invited_by_teacher"),
                });
            }
        }
        return (true, "", items, Int(data, "used"), limit);
    }

    /// <summary>老师移除某个家长与学生的绑定（家长换号、误绑等）。</summary>
    public static async Task<(bool Ok, string Error)> UnbindAsync(string studentKey, int parentUserNo,
        CancellationToken ct = default)
    {
        var body = new { student_key = studentKey ?? "", parent_user_no = parentUserNo };
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync(PathUnbind, body, ct);
        return (ok, error);
    }

    /// <summary>
    /// 给某个学生生成绑定码（家长凭它绑定孩子）。<b>同一个学生同时只有一个有效码</b>——
    /// 再生成会自动作废上一个，所以重发前要提醒老师：已发出去的旧码会失效。
    /// </summary>
    public static async Task<BindCode> NewBindCodeAsync(string studentKey, int expiresDays,
        bool forceNew = false, CancellationToken ct = default)
    {
        // forceNew=true：作废这个学生手上未用的旧码，生成全新的一张（家长丢了条子/怀疑泄露时用）
        var body = new { student_key = studentKey ?? "", expires_days = expiresDays, force_new = forceNew };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathBindCode, body, ct);
        if (!ok) return BindCode.Fail(error);
        var stu = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("student", out var s) ? s : default;
        return new BindCode
        {
            Ok = true,
            Code = Str(data, "code"),
            StudentKey = Str(data, "student_key"),
            ExpiresAt = Str(data, "expires_at"),
            StudentName = Str(stu, "name"),
            StudentNo = Str(stu, "no"),
            ClassName = Str(stu, "class_name"),
            Reused = Bool(data, "reused"),
        };
    }

    /// <summary>
    /// 批量取码：一次请求拿到多个学生的绑定码（默认复用已有码，不换码）。
    /// 用于「勾选学生 → 打印绑定条」，避免一个一个请求、也避免把已发出去的码作废。
    /// </summary>
    public static async Task<(bool Ok, string Error, List<BindCodeBatchItem> Items)> NewBindCodesAsync(
        IEnumerable<string> studentKeys, int expiresDays, bool forceNew = false, CancellationToken ct = default)
    {
        var keys = (studentKeys ?? Array.Empty<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToList();
        var items = new List<BindCodeBatchItem>();
        if (keys.Count == 0) return (false, "missing_student", items);
        var body = new { student_keys = keys, expires_days = expiresDays, force_new = forceNew };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathBindCodes, body, ct);
        if (!ok) return (false, error, items);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                items.Add(new BindCodeBatchItem
                {
                    StudentKey = Str(e, "student_key"),
                    Code = Str(e, "code"),
                    Error = Str(e, "error"),
                    Reused = Bool(e, "reused"),
                });
            }
        }
        return (true, "", items);
    }

    /// <summary>家长扫这个二维码（或打开这个网址）就能绑定孩子——这是印在绑定条上的东西。</summary>
    public static string BuildParentUrl(string code)
        => CampusAuth.Shared.ServerBase.TrimEnd('/') + "/p/?c=" + Uri.EscapeDataString(code ?? "");

    /// <summary>绑定条上的日期显示（只取到分钟）。</summary>
    public static string DateText(string iso)
    {
        if (iso.Length < 16) return iso;
        return iso[..16].Replace('T', ' ');
    }

    // ═══════════════════════ 共享考试方案（只含坐标） ═══════════════════════

    /// <summary>
    /// 把当前场次的方案共享到云端：只上传题框坐标、题号/题型/满分/答案/评分标准，
    /// 不上传任何图片、学生姓名/学号、成绩。发布者再次共享时原地更新旧记录。
    /// </summary>
    public static async Task<(bool Ok, string Error, SharedExamInfo? Info)> SharePlanAsync(
        SmallExamSession session, CancellationToken ct = default)
    {
        var plan = ClonePlanForShare(session.Plan);
        if (!plan.IsReady) return (false, "invalid_plan", null);

        var canUpdate = session.SharedFromId.Length > 0
                        && session.SharedOwnerUserNo != 0
                        && session.SharedOwnerUserNo == CampusAuth.Shared.UserNo;
        var body = new Dictionary<string, object?>
        {
            ["id"] = canUpdate ? session.SharedFromId : "",
            ["name"] = session.Name,
            ["grade"] = session.Grade,
            ["subject"] = session.Subject,
            ["term"] = session.Term,
            ["exam_date"] = session.ExamDate?.ToString("yyyy-MM-dd") ?? "",
            ["plan"] = JsonSerializer.SerializeToElement(plan, ShareJson),
        };

        var path = canUpdate ? PathExamShareUpdate : PathExamShareCreate;
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(path, body, ct);
        if (!ok && canUpdate && error == "not_owner")
        {
            // 本地记录的发布者信息过期（例如换账号重新登录）：退回新建/按名称匹配更新
            body["id"] = "";
            (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathExamShareCreate, body, ct);
        }
        if (!ok) return (false, error, null);

        var item = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("item", out var el) ? el : default;
        var info = ReadShared(item);
        info.ShareCode = Str(data, "share_code");
        info.Updated = canUpdate || Bool(data, "updated");
        return (true, "", info);
    }

    /// <summary>发布者删除（停止）自己发布的共享；已加入老师的本地场次不受影响。</summary>
    public static async Task<(bool Ok, string Error)> RevokeSharedAsync(
        string shareId, CancellationToken ct = default)
    {
        var (ok, error, _) = await CampusAuth.Shared.PostJsonAsync(
            PathExamShareRevoke, new { id = shareId }, ct);
        return (ok, error);
    }

    /// <summary>列出同单位（以及自己）仍有效的共享考试；可按 年级 / 科目 / 关键字 筛选。</summary>
    public static async Task<(bool Ok, string Error, List<SharedExamInfo> Items)> ListSharedAsync(
        string grade = "", string subject = "", string keyword = "", CancellationToken ct = default)
    {
        var list = new List<SharedExamInfo>();
        var query = "";
        if (grade.Trim().Length > 0) query += (query.Length == 0 ? "?" : "&") + "grade=" + Uri.EscapeDataString(grade.Trim());
        if (subject.Trim().Length > 0) query += (query.Length == 0 ? "?" : "&") + "subject=" + Uri.EscapeDataString(subject.Trim());
        if (keyword.Trim().Length > 0) query += (query.Length == 0 ? "?" : "&") + "q=" + Uri.EscapeDataString(keyword.Trim());
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(PathExamShareList + query, ct);
        if (!ok) return (false, error, list);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray()) list.Add(ReadShared(el));
        }
        return (true, "", list);
    }

    /// <summary>凭共享码（code）或云端 Id（id）加入一份共享考试，返回方案正文。</summary>
    public static async Task<(bool Ok, string Error, SharedExamInfo? Info, ExamPlan? Plan)> JoinSharedAsync(
        string codeOrId, bool byId, CancellationToken ct = default)
    {
        var body = byId ? (object)new { id = codeOrId } : new { code = codeOrId };
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathExamShareJoin, body, ct);
        if (!ok) return (false, error, null, null);

        var item = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("item", out var el) ? el : default;
        var info = ReadShared(item);
        ExamPlan? plan = null;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("plan", out var p)
            && p.ValueKind == JsonValueKind.Object)
        {
            plan = JsonSerializer.Deserialize<ExamPlan>(p.GetRawText(), ShareJson);
        }
        if (plan is null) return (false, "share_corrupted", null, null);
        plan.NormalizePages();
        foreach (var page in plan.Pages)
        {
            page.TemplateImage = "";
            page.FrameRotation = 0;
        }
        return (true, "", info, plan);
    }

    /// <summary>共享前深拷贝方案并彻底清空图片路径（共享只带坐标）。</summary>
    private static ExamPlan ClonePlanForShare(ExamPlan src)
    {
        var json = JsonSerializer.Serialize(src, ShareJson);
        var copy = JsonSerializer.Deserialize<ExamPlan>(json, ShareJson) ?? new ExamPlan();
        copy.NormalizePages();
        copy.TemplateImage = "";
        copy.Questions = [];
        foreach (var p in copy.Pages)
        {
            p.TemplateImage = "";
            // 共享的是「正确方向」的坐标：底图尺寸按正确方向换算，视角旋转不带给别人
            if (p.FrameRotation is 90 or 270) (p.BaseWidth, p.BaseHeight) = (p.BaseHeight, p.BaseWidth);
            p.FrameRotation = 0;
            foreach (var q in p.Questions)
                if (q.Bbox.Length != 4) q.Bbox = [0, 0, 1, 1];
        }
        return copy;
    }

    private static SharedExamInfo ReadShared(JsonElement el) => new()
    {
        Id = Str(el, "id"),
        Name = Str(el, "name"),
        Grade = Str(el, "grade"),
        Subject = Str(el, "subject"),
        Term = Str(el, "term"),
        ExamDate = Str(el, "exam_date"),
        OwnerName = Str(el, "owner_name"),
        OwnerUserNo = Int(el, "owner_user_no"),
        ShareCode = Str(el, "share_code"),
        OrgCode = Str(el, "org_code"),
        PageCount = Int(el, "page_count"),
        QuestionCount = Int(el, "question_count"),
        CreatedAt = Str(el, "created_at"),
        UpdatedAt = Str(el, "updated_at"),
        Mine = el.ValueKind == JsonValueKind.Object
               && el.TryGetProperty("mine", out var m) && m.ValueKind == JsonValueKind.True,
        Global = el.ValueKind == JsonValueKind.Object
                 && el.TryGetProperty("global", out var g) && g.ValueKind == JsonValueKind.True,
    };
}
