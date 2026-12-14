using NUnit.Framework;
using Quartz;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Tests.Cron;

[TestFixture]
public class CronExpressionTests
{
    [TestCase("*/5 * * * *", "0 */5 * * * ?")]
    [TestCase("0 12 * * 1-5", "0 0 12 ? * 1-5")]
    [TestCase("30 8 1,15 * *", "0 30 8 1,15 * ?")]
    [TestCase("0 0 1 1 *", "0 0 0 1 1 ?")]
    [TestCase("  */10   *   *   *   *  ", "0 */10 * * * ?")]
    public void NormalizeCronExpression_FivePartUnixCron_ConvertsToValidQuartzCron(string input, string expected)
    {
        var result = TaskSchedulerService.NormalizeCronExpression(input);

        Assert.That(result, Is.EqualTo(expected));
        Assert.That(CronExpression.TryParse(result, out _), Is.True, $"Normalized expression '{result}' should be a valid Quartz Cron expression");
    }

    [TestCase("0 0 12 * * ?")]
    [TestCase("0 */5 * * * ?")]
    [TestCase("0 0 12 1 1 ? 2026")]
    public void NormalizeCronExpression_SixOrSevenPartQuartzCron_KeptUnchanged(string input)
    {
        var result = TaskSchedulerService.NormalizeCronExpression(input);

        Assert.That(result, Is.EqualTo(input));
        Assert.That(CronExpression.TryParse(result, out _), Is.True);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("not_a_cron")]
    public void NormalizeCronExpression_InvalidOrEmpty_ReturnsAsIs(string input)
    {
        var result = TaskSchedulerService.NormalizeCronExpression(input);
        Assert.That(result, Is.EqualTo(input));
    }

    [Test]
    public void CronExpressionValidation_QuartzSpecificRules_AccuratelyDifferentiatesValidAndInvalid()
    {
        // 越界时间与非法字段数无效（使用运行期值避免触发 Quartz 4 编译期 QZ0001 字面量诊断）
        string invalidHour = "0 0 25 * * ?";
        string invalidMinute = "0 60 12 * * ?";
        string tooFewFields = "0 0 12 * *";
        using (Assert.EnterMultipleScope())
        {
            // Quartz 4.x 已放宽 day-of-month 与 day-of-week 同时为 * 的限制
            Assert.That(CronExpression.TryParse("0 0 12 * * *", out _), Is.True);

            // 使用问号 ? 的标准写法同样有效
            Assert.That(CronExpression.TryParse("0 0 12 * * ?", out _), Is.True);
            Assert.That(CronExpression.TryParse("0 0 12 ? * MON-FRI", out _), Is.True);

            Assert.That(CronExpression.TryParse(invalidHour, out _), Is.False); // 小时超出 23
            Assert.That(CronExpression.TryParse(invalidMinute, out _), Is.False); // 分钟超出 59
            Assert.That(CronExpression.TryParse(tooFewFields, out _), Is.False); // 非完整 Quartz Cron 字段
        }
    }
}
