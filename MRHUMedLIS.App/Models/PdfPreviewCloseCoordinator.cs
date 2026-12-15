namespace MRHUMedLIS.App.Models;

public enum PdfPreviewCloseChoice { Cancel, Save, Discard }

public sealed class PdfPreviewCloseCoordinator
{
    // Called on the preview's UI thread; keep the guard across every awaited operation.
    private bool _pending;

    public async Task<bool> RequestCloseAsync(Func<bool> isExpired,
        Func<Task<PdfPreviewCloseChoice>> choose,
        Func<Task> saveSignatories, Func<Task<bool>> savePdf,
        Func<Task> warnNoNewPdf, Action<string> showError)
    {
        if (isExpired()) return true;
        if (_pending) return false;
        _pending = true;
        try
        {
            var choice = await choose();
            if (isExpired()) return true;
            switch (choice)
            {
                case PdfPreviewCloseChoice.Save:
                    await saveSignatories();
                    if (isExpired()) return true;
                    var saved = await savePdf();
                    return isExpired() || saved;
                case PdfPreviewCloseChoice.Discard:
                    await warnNoNewPdf();
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception ex)
        {
            if (isExpired()) return true;
            showError(ex.Message);
            return false;
        }
        finally { _pending = false; }
    }
}
