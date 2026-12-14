using System.Threading.Channels;

namespace Recto.Pdf;

// Async entry points live in a separate, safe part of the class: C# does not allow awaiting in an unsafe context.
public sealed partial class PdfDocument
{
    public static Task<PdfDocument> OpenAsync(string path, string? password = null)
    {
        return Task.Run(async () =>
        {
            var (buffer, size) = ReadFile(path);
            return await PdfWorker.Run(() => Load(path, buffer, size, password), WorkPriority.Visible).ConfigureAwait(false);
        });
    }

    /// <summary>Every page's annotations. A page that can't be loaded has none, so it doesn't hide the others'.</summary>
    public Task<List<PdfAnnotation>> GetAllAnnotationsAsync(CancellationToken token)
    {
        return Task.Run(async () =>
        {
            var all = new List<PdfAnnotation>();
            for (int i = 0; i < PageCount;)
            {
                int start = i;
                i = await PdfWorker.Run(() => ReadAnnotationsBatch(start, 32, all, token), WorkPriority.Background, token).ConfigureAwait(false);
            }
            return all;
        }, token);
    }

    /// <summary>Reads the page labels in batches; see <see cref="EnsurePageLabelsAsync"/>.</summary>
    private async Task LoadPageLabelsAsync()
    {
        for (int i = 1; i < PageCount;)
        {
            int start = i;
            i = await PdfWorker.Run(() => ReadPageLabelBatch(start, 256), WorkPriority.Normal).ConfigureAwait(false);
        }
        _labelsLoaded = true;
    }

    /// <summary>
    /// Reads every page's search text ahead of a search, in the order searches go, while the worker has
    /// nothing else to do.
    /// </summary>
    public Task ReadSearchTextAsync(CancellationToken token)
    {
        return Task.Run(async () =>
        {
            for (int i = 0; i < PageCount;)
            {
                if (Volatile.Read(ref _searchTexts[i]) is not null)
                {
                    i++;
                    continue;
                }
                int start = i;
                i = await PdfWorker.Run(() => ReadSearchTextBatch(start, 16, token), WorkPriority.Idle, token).ConfigureAwait(false);
            }
        }, token);
    }

    /// <summary>
    /// Searches every page in order, off the calling thread, passing on each page's hits as soon as it's searched.
    /// Faults with the exception that stopped it, if any.
    /// </summary>
    public ChannelReader<(int Page, IReadOnlyList<SearchHit> Hits)> Search(string query, SearchOptions options, CancellationToken token)
    {
        var channel = Channel.CreateUnbounded<(int, IReadOnlyList<SearchHit>)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var prepared = TextSearch.Prepare(query, options);
        if (prepared.IsEmpty)
        {
            channel.Writer.TryComplete();
            return channel.Reader;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var buffer = new TextSearch.SearchBuffer();
                long lastProgress = Environment.TickCount64;
                for (int i = 0; i < PageCount; i++)
                {
                    string? text = Volatile.Read(ref _searchTexts[i]);
                    bool loaded = text is null;
                    if (loaded) text = await GetSearchTextAsync(i, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var hits = TextSearch.Find(text!, i, in prepared, buffer);
                    if (hits.Count > 0)
                    {
                        channel.Writer.TryWrite((i, hits));
                        lastProgress = Environment.TickCount64;
                    }
                    else if (loaded)
                    {
                        long now = Environment.TickCount64;
                        if (now - lastProgress >= 100)
                        {
                            channel.Writer.TryWrite((i, TextSearch.EmptyHits));
                            lastProgress = now;
                        }
                    }
                }
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        });
        return channel.Reader;
    }
}
