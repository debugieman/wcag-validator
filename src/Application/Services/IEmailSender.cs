namespace WcagAnalyzer.Application.Services;

public interface IEmailSender
{
    Task SendAnalysisReportAsync(string to, string siteUrl, int score, byte[] pdfBytes, CancellationToken cancellationToken = default);
    Task SendAnalysisFailedAsync(string to, string siteUrl, CancellationToken cancellationToken = default);
    Task SendAdminAlertAsync(string subject, string message, CancellationToken cancellationToken = default);
}
