using System.Diagnostics.CodeAnalysis;
using API.Schema.ActionsContext;
using API.Schema.ActionsContext.Actions;

namespace API.Workers;

public class MoveFileOrFolderWorker(string toLocation, string fromLocation, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn)
{
    public readonly string FromLocation = fromLocation;
    public readonly string ToLocation = toLocation;
    
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ActionsContext ActionsContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        ActionsContext = GetContext<ActionsContext>(serviceScope);
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        try
        {
            if (Directory.Exists(FromLocation))
            {
                if (Directory.Exists(ToLocation) || File.Exists(ToLocation)) //Do not override existing
                {
                    Log.ErrorFormat("Folder already exists at {0}", ToLocation);
                    return [];
                }
                MoveDirectory(FromLocation, ToLocation);
            }
            else if (File.Exists(FromLocation))
            {
                if (File.Exists(ToLocation)) //Do not override existing
                {
                    Log.ErrorFormat("File already exists at {0}", ToLocation);
                    return [];
                }
                if (Path.GetDirectoryName(ToLocation) is { Length: > 0 } parent)
                    Directory.CreateDirectory(parent);
                File.Move(FromLocation, ToLocation); // copies and deletes when it's another disk
            }
            else
            {
                Log.ErrorFormat("Nothing to move at {0}", FromLocation);
                return [];
            }
        }
        catch (Exception e)
        {
            Log.Error(e);
            return [];
        }

        ActionsContext.Actions.Add(new DataMovedActionRecord(FromLocation, ToLocation));
        if(await ActionsContext.Sync(CancellationToken, GetType(), "Library Moved") is { success: false } actionsContextException)
            Log.ErrorFormat("Failed to save database changes: {0}", actionsContextException.exceptionMessage);

        return [];
    }

    /// <summary>Moves a folder; between disks (where a plain move fails) it's copied and the original deleted</summary>
    private static void MoveDirectory(string from, string to)
    {
        if (Path.GetDirectoryName(to) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        try
        {
            Directory.Move(from, to);
        }
        catch (IOException)
        {
            CopyDirectory(from, to);
            Directory.Delete(from, true);
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Join(to, Path.GetFileName(file)));
        foreach (string dir in Directory.EnumerateDirectories(from))
            CopyDirectory(dir, Path.Join(to, Path.GetFileName(dir)));
    }

    public override string ToString() => $"{base.ToString()} {FromLocation} {ToLocation}";
}