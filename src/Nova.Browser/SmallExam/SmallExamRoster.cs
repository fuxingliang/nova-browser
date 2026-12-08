using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>名册里的一个学生（学号可省略；判断"这一份属于谁"以学号优先，其次姓名）。</summary>
public sealed class RosterStudent
{
    public string No { get; set; } = "";
    public string Name { get; set; } = "";

    public override string ToString() =>
        No.Length > 0 && Name.Length > 0 ? $"{No} {Name}" : (Name.Length > 0 ? Name : No);
}

/// <summary>
/// 班级库里的一个班（<b>独立于场次、长期维护</b>）：班名 + 学期 + 该班名册。
/// 老师在这里维护一次，之后每场考试勾选参加的班级即可，不必每场重录名册。
/// </summary>
public sealed class ClassRoster
{
    /// <summary>稳定标识（场次快照记它，班级改名/挪学期后仍能追溯）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>班名（如 2605 / 七(3)班）。</summary>
    public string Name { get; set; } = "";

    /// <summary>学期（如 2026-2027-1；可空）。</summary>
    public string Term { get; set; } = "";

    /// <summary>该班名册。</summary>
    public List<RosterStudent> Students { get; set; } = [];

    /// <summary>列表里显示的文本。</summary>
    [JsonIgnore]
    public string Display => Term.Trim().Length > 0
        ? $"{Name}（{Term.Trim()}，{Students.Count} 人）"
        : $"{Name}（{Students.Count} 人）";

    public override string ToString() => Display;
}

/// <summary>
/// 某场次选中的班级 —— <b>名册快照</b>：建场次/改选班级时从班级库（<see cref="ClassRoster"/>）拷一份过来。
/// 之后老师再改班级库（加人/改名）都不动已考过的场次，历史成绩永远对得上。
/// </summary>
public sealed class SessionClass
{
    /// <summary>来源班级库的 Id（空 = 名册是手输/旧数据迁移来的，没对应班级）。</summary>
    public string ClassId { get; set; } = "";

    public string Name { get; set; } = "";
    public string Term { get; set; } = "";
    public List<RosterStudent> Students { get; set; } = [];

    [JsonIgnore]
    public string Display => $"{Name}（{Students.Count} 人）";

    public override string ToString() => Display;
}

/// <summary>名册与已收答卷的核对结果。</summary>
public sealed class RosterReport
{
    /// <summary>名册人数（0 = 未设名册，一切核对都不做）。</summary>
    public int Expected { get; init; }
    /// <summary>实际收到的人数。</summary>
    public int Received { get; init; }
    /// <summary>名册里有、但一份都没收到。</summary>
    public List<string> Missing { get; init; } = [];
    /// <summary>收到了，但页数没拍齐（只在使用多页方案时有意义）。</summary>
    public List<string> Partial { get; init; } = [];
    /// <summary>收到的答卷不在名册里（可能传错场次 / 学号录错）。</summary>
    public List<string> Unknown { get; init; } = [];
    /// <summary>学号对得上名册、但姓名不一致（多半是选错人或学号录错）。</summary>
    public List<string> NameMismatch { get; init; } = [];

    public bool Ok => Expected > 0 && Missing.Count == 0 && Partial.Count == 0
                      && Unknown.Count == 0 && NameMismatch.Count == 0;

    /// <summary>一句话摘要（列表头上显示）。</summary>
    public string Summary
    {
        get
        {
            if (Expected == 0) return "未设名册";
            var s = $"应考 {Expected} · 已收 {Received}";
            if (Missing.Count > 0) s += $" · 缺交 {Missing.Count}";
            if (Partial.Count > 0) s += $" · 缺页 {Partial.Count}";
            if (Unknown.Count > 0) s += $" · 名册外 {Unknown.Count}";
            if (NameMismatch.Count > 0) s += $" · 姓名不符 {NameMismatch.Count}";
            return Ok ? s + " · 齐全" : s;
        }
    }

    /// <summary>明细（多行；没有问题时返回空串）。</summary>
    public string Detail()
    {
        var sb = new StringBuilder();
        if (Missing.Count > 0) sb.AppendLine("缺交：" + string.Join("、", Missing));
        if (Partial.Count > 0) sb.AppendLine("页数不齐：" + string.Join("、", Partial));
        if (Unknown.Count > 0) sb.AppendLine("不在名册：" + string.Join("、", Unknown));
        if (NameMismatch.Count > 0) sb.AppendLine("姓名不符：" + string.Join("、", NameMismatch));
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// 学生名册：文本 ⇄ 结构化，以及与已收答卷的核对（谁没交 / 谁多交 / 谁张冠李戴 / 谁的页没拍齐）。
/// 名册只是"对账用"的，不参与判分；没设名册时所有核对都跳过。
/// </summary>
public static class SmallExamRoster
{
    /// <summary>
    /// 解析名册文本：一行一个学生，写成「学号 姓名」或只有「姓名」；
    /// 分隔符空格/制表/逗号/分号都认，可直接从 Excel 一整列/两列粘贴。
    /// </summary>
    public static List<RosterStudent> Parse(string? text)
    {
        var list = new List<RosterStudent>();
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var parts = line.Split([' ', '\t', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var s = parts.Length == 1
                ? new RosterStudent { Name = parts[0] }
                : new RosterStudent { No = parts[0], Name = string.Concat(parts.Skip(1)) };
            if (list.Any(x => x.No == s.No && x.Name == s.Name)) continue;   // 去重
            list.Add(s);
        }
        return list;
    }

    /// <summary>渲染成可编辑文本（再解析回来无损）。</summary>
    public static string Format(IEnumerable<RosterStudent> roster) =>
        string.Join("\n", roster.Select(r => r.ToString()));

    /// <summary>把班级库里的一个班拷成场次快照（改班级库不动历史场次）。</summary>
    public static SessionClass Snapshot(ClassRoster c) => new()
    {
        ClassId = c.Id,
        Name = c.Name,
        Term = c.Term,
        Students = c.Students.Select(s => new RosterStudent { No = s.No, Name = s.Name }).ToList(),
    };

    /// <summary>这一份答卷与名册里的这个学生是否同一个人（学号优先，其次姓名）。</summary>
    public static bool SameStudent(ReceivedPaper p, RosterStudent s) =>
        s.No.Length > 0 ? string.Equals(p.StudentNo, s.No, StringComparison.Ordinal)
                        : s.Name.Length > 0 && string.Equals(p.StudentName, s.Name, StringComparison.Ordinal);

    /// <summary>
    /// 这一份答卷是否属于该班：APK 报了班级就先比班级（多班同考时各班学号都从 1 开始，只能靠班级区分），
    /// 没报班级（老客户端 / 单班考试）才退回只看学号姓名。
    /// </summary>
    public static bool InClass(ReceivedPaper p, SessionClass c)
    {
        if (p.ClassId.Length > 0 && c.ClassId.Length > 0)
        {
            if (!string.Equals(p.ClassId, c.ClassId, StringComparison.Ordinal)) return false;
        }
        else if (p.ClassName.Length > 0 && c.Name.Length > 0 &&
                 !string.Equals(p.ClassName, c.Name, StringComparison.Ordinal))
        {
            return false;
        }
        return c.Students.Any(s => SameStudent(p, s));
    }

    /// <summary>
    /// 把名册与已收答卷比对；未设名册时返回「未设名册」的报告。
    /// 一场考试有多个班时，缺交/缺页/姓名不符<b>按班分组</b>（每条前缀 <c>[班名]</c>）。
    /// </summary>
    public static RosterReport Check(SmallExamSession session)
    {
        var classes = session.Classes.Where(c => c.Students.Count > 0).ToList();
        var expected = classes.Sum(c => c.Students.Count);
        var papers = session.Papers;
        // 一摞（StackId）= 一个人：第 2 页起常常没有学号，只按「学号+姓名」会多数人
        var received = papers.Select(p => SmallExamStudentRow.KeyOf(session, p)).Distinct().Count();
        if (expected == 0) return new RosterReport { Received = received };

        var pages = session.Plan.PageCount;
        var multi = classes.Count > 1;              // 多班才加班名前缀，单班保持干净
        var missing = new List<string>();
        var partial = new List<string>();
        var mismatch = new List<string>();
        var claimed = new List<ReceivedPaper>();

        foreach (var cls in classes)
        {
            var pre = multi ? $"[{cls.Name}] " : "";
            foreach (var stu in cls.Students)
            {
                var mine = papers.Where(p => InClass(p, cls) && SameStudent(p, stu)).ToList();
                if (mine.Count == 0) { missing.Add(pre + stu); continue; }
                claimed.AddRange(mine);

                var name = mine.Select(p => p.StudentName).FirstOrDefault(n => n is { Length: > 0 });
                if (stu.Name.Length > 0 && name is not null && name != stu.Name)
                    mismatch.Add(pre + (stu.No.Length > 0
                        ? $"学号{stu.No}：名册是「{stu.Name}」，收到的却是「{name}」"
                        : $"名册是「{stu.Name}」，收到的却是「{name}」"));

                if (pages > 0)
                {
                    var got = mine.Select(p => p.PageNo).Distinct().Count();
                    if (got < pages) partial.Add(pre + $"{stu}（{got}/{pages}）");
                }
            }
        }

        var unknown = papers.Where(p => !claimed.Contains(p))
            .Select(p => p.WhoText)
            .Where(x => x.Length > 0)
            .Distinct()
            .ToList();

        return new RosterReport
        {
            Expected = expected,
            Received = received,
            Missing = missing,
            Partial = partial,
            Unknown = unknown,
            NameMismatch = mismatch,
        };
    }
}
