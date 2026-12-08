using System.Collections.Generic;
using System.Linq;

namespace Nova.Browser;

/// <summary>
/// 把一场考试的成绩打包成"云端契约"结构（纯逻辑：不碰界面、不碰文件，便于回归自检）。
/// <para>
/// 口径与「导出成绩表」严格一致，避免家长看到的分数和老师导出的对不上：
/// <list type="bullet">
///   <item>学生身份 = 一摞答卷（<see cref="ReceivedPaper.StackId"/>），退回 班级 + 学号 + 姓名；
///         一份卷子可能拍成多页，第 2 页起常常只写了姓名，必须按摞合并；</item>
///   <item>每人总分 = 各页 <see cref="ReceivedPaper.Score"/> 之和；</item>
///   <item>每人满分 = 整卷题目满分之和（<see cref="ExamQuestion.MaxScore"/>，与判分提示词同源）；</item>
///   <item>逐题得分 = 各页 <see cref="ReceivedPaper.ScoresByQuestion"/> 合并后按题取。</item>
/// </list>
/// </para>
/// </summary>
public static class SmallExamScorePayload
{
    /// <summary>判分完成的答卷才上传：没判的传上去只会是 0 分，会误导家长。</summary>
    public const string StageGraded = "已判分";

    /// <summary>一个学生的成绩。</summary>
    public sealed record StudentScore(
        string ClassId, string ClassName, string No, string Name,
        double Total, double Full, IReadOnlyList<QuestionScore> Detail);

    /// <summary>一道题的得分（<paramref name="Kind"/> 是题型：选择/填空/判断/解答）。</summary>
    public sealed record QuestionScore(string No, string Kind, double Score, double Max);

    /// <summary>按学生汇总本场次已判分的答卷；没判过的自动排除。</summary>
    public static List<StudentScore> Build(SmallExamSession session)
    {
        var questions = session.Plan.AllQuestions.ToList();
        var full = questions.Sum(q => (double)q.MaxScore);
        var rows = new List<StudentScore>();

        // 分组口径与「按学生」列表完全一致：一摞（StackId）优先。
        // 不能只按「学号+姓名」——第 2 页起手机常常只写姓名，学号/班级都是空的，
        // 同一人会被拆成两行，其中一行落进「未分班」。
        var groups = session.Papers
            .Where(Uploadable)
            .GroupBy(p => SmallExamStudentRow.KeyOf(session, p))
            .Select(g =>
            {
                var pages = g.OrderBy(x => x.PageNo).ThenBy(x => x.Seq).ToList();
                return new
                {
                    No = pages.Select(x => x.StudentNo).FirstOrDefault(x => x.Length > 0) ?? "",
                    Name = pages.Select(x => x.StudentName).FirstOrDefault(x => x.Length > 0) ?? "",
                    Pages = pages,
                };
            })
            .OrderBy(g => g.Pages[0].Seq)
            .ToList();

        foreach (var g in groups)
        {
            var byQid = new Dictionary<string, int>();
            foreach (var p in g.Pages)
                foreach (var kv in p.ScoresByQuestion) byQid[kv.Key] = kv.Value;

            var detail = questions
                .Select(q => new QuestionScore(
                    q.No, q.Kind,
                    byQid.TryGetValue(q.Qid, out var sc) ? sc : 0,
                    q.MaxScore))
                .ToList();

            var (classId, className) = ClassOf(session, g.Pages);
            rows.Add(new StudentScore(classId, className, g.No, g.Name, g.Pages.Sum(p => (double)p.Score), full, detail));
        }
        return rows;
    }

    /// <summary>学号/姓名都空白的答卷跳过（传上去家长也认不出是谁）。</summary>
    public static int CountGraded(SmallExamSession session) => session.Papers.Count(Uploadable);

    /// <summary>这份答卷该不该上云：判分完成，且认得出是谁。</summary>
    private static bool Uploadable(ReceivedPaper p) =>
        p.Stage == StageGraded && (p.StudentNo.Length > 0 || p.StudentName.Length > 0);

    /// <summary>
    /// 学生属于哪个班：把同一人的所有页放在一起看——哪一页带了班名/班 Id 就用哪一页的
    /// （第 1 页通常有，后面几页往往只写姓名）；都没带再按场次快照的班名反查班 Id。
    /// 班 Id 参与云端"学生身份"的派生，所以尽量别丢。
    /// </summary>
    private static (string Id, string Name) ClassOf(SmallExamSession session, IReadOnlyList<ReceivedPaper> pages)
    {
        foreach (var p in pages)
        {
            if (p.ClassName.Length == 0) continue;
            var id = p.ClassId.Length > 0
                ? p.ClassId
                : session.Classes.FirstOrDefault(c => c.Name == p.ClassName)?.ClassId ?? "";
            return (id, p.ClassName);
        }
        foreach (var p in pages)
        {
            var name = session.ClassOf(p);
            if (name.Length == 0) continue;
            var id = session.Classes.FirstOrDefault(c => c.Name == name)?.ClassId ?? "";
            return (id, name);
        }
        return ("", "");
    }
}
