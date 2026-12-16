using System.Threading.Channels;
using MySync.Data.Models;
using MySync.Data.Operations;
using MySync.Utilities;

namespace MySync.Syncing;

public class Syncer : IDisposable
{
    readonly TimeSpan _initialDelay;
    readonly TimeSpan _iterationDelay;
    readonly CancellationTokenSource _skipInitialDelayCts;
    readonly ChannelWriter<DbOperation> _operationWriter;
    readonly Requestor _requestor;

    Syncer(ChannelWriter<DbOperation> operationWriter, Requestor requestor)
    {
        _initialDelay = TimeSpan.FromMinutes(5); // [1]
        _iterationDelay = TimeSpan.FromMinutes(1);
        _skipInitialDelayCts = new CancellationTokenSource();
        _operationWriter = operationWriter;
        _requestor = requestor;
    }

    public static async Task<Syncer?> TryCreateAsync(ChannelWriter<DbOperation> operationWriter)
    {
        var requestor = await Requestor.TryCreateAsync();
        return requestor is not null ? new Syncer(operationWriter, requestor) : null;
    }

    public async Task RunAsync(CancellationToken cToken)
    {
        await TaskEx.TryDelay(_initialDelay, _skipInitialDelayCts.Token);
        while (!cToken.IsCancellationRequested)
        {
            var tcs = new TaskCompletionSource<PathEntry[]>();
            _operationWriter.TryWrite(new GetPaths(tcs));
            var pathEntries = await tcs.Task.TryWaitAsync(cToken);
            if (pathEntries is null || !await TryProcessItems(pathEntries, cToken)) // [2]
            {
                LogUtils.PrintInfo("The Syncer is quitting");
                return; // [3]
            }
            await TaskEx.TryDelay(_iterationDelay, cToken);
        }
    }

    async Task<bool> TryProcessItems(PathEntry[] pathEntries, CancellationToken cToken)
    {
        var seen = new HashSet<string>();
        foreach (var pathEntry in pathEntries)
        {
            if (seen.Add(pathEntry.Path)) // [4]
            {
                var b = FileUtils.TryGetTargetKind(pathEntry.Path) switch
                {
                    FileUtils.TargetKind.File      => await _requestor.TryUploadFileAsync(pathEntry, cToken),
                    FileUtils.TargetKind.Directory => await _requestor.TryCreateDirectoryAsync(pathEntry, cToken),
                    FileUtils.TargetKind.None      => await _requestor.TryDeleteAsync(pathEntry, cToken),
                    _ => false
                };
                if (!b)
                    return false;
            }
            _operationWriter.TryWrite(new DeletePath(pathEntry.Id));
        }
        return true;
    }

    public void SkipInitialDelay()
    {
        _skipInitialDelayCts.Cancel();
    }

    public void Dispose()
    {
        _skipInitialDelayCts.Dispose();
    }
}

/*
    [1]
        I have my computer run this program upon startup. I need to manually set up the connection, hence the delay.
        I may not need the delay (if I restart the program and the connection is already active), hence the cts.

    [2]
        PathEntry is null if cToken has been canceled or the Interactor died.

    [3]
        If an unexpected error happens, it just quits. For now, implementing a retry mechanism other than "read the
        logs, manually restart the program" seems unnecessary.

    [4]
        Let P denote pathEntry.Path. Suppose that P is not contained in the set. At time t1, the program looks
        at what P identifies on the disk (a file, a folder or nothing) and sends a request R to OneDrive.
        It resumes the foreach and encounters P again. If this "if check" was omitted, then at time t2 it would
        send some request R'.

        If R' asked OneDrive the same thing as R did (delete this thing, upload this content, create this directory),
        then it would not alter OneDrive's state.

        If R' asked for something different, then it would indeed be useful.
        However, in this scenario a filesystem event on P must have happened after t1. If this event is written
        in the db, then what R' would have asked (or even something newer) will be asked in the future.
        
        The case in which R' asks the same as R is relevant: some programs can emit 10+ events on the same filepath
        when you save the file. Then, "seen" prevents the program from updating the same content 10+ times in a row.
*/