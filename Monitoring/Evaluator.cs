using System.Threading.Channels;
using MySync.Data.Operations;
using MySync.Utilities;
using static System.IO.WatcherChangeTypes;

namespace MySync.Monitoring;

class Evaluator
{
	readonly RulesManager _rulesManager;
	readonly ChannelReader<FileSystemEventArgs> _eventReader;
	readonly ChannelWriter<DbOperation> _operationWriter;
	bool _isFaulted;

	Evaluator(RulesManager rulesManager, ChannelReader<FileSystemEventArgs> eventReader, ChannelWriter<DbOperation> operationWriter)
	{
		_rulesManager = rulesManager;
		_eventReader = eventReader;
		_operationWriter = operationWriter;
		_isFaulted = false;
	}

	internal async static Task<Evaluator?> TryCreateAsync(ChannelReader<FileSystemEventArgs> eventReader, ChannelWriter<DbOperation> operationWriter)
	{
		var rulesManager = await RulesManager.TryCreateAsync();
		return rulesManager is not null ? new Evaluator(rulesManager, eventReader, operationWriter) : null;
	}

	internal async Task RunAsync()
	{
    	await foreach (var e in _eventReader.ReadAllAsync())
		{
			if (_isFaulted || IsMalformedEvent(e))
				continue;
			if (e.FullPath == FileUtils.RulesPath)
			{
				if (!await _rulesManager.TryReloadAsync())
				{
					_isFaulted = true;
					LogUtils.PrintInfo("The Evaluator faulted");
					continue;
				}
			}
			HandleEvent(e);
		}
    }

	bool IsMalformedEvent(FileSystemEventArgs e)
	{
		var s = "";
		if (Path.TrimEndingDirectorySeparator(e.FullPath) == FileUtils.SyncPath) // [0]
			s += $"\n\thas FullPath={FileUtils.SyncPath}";
		if (e is RenamedEventArgs g && Path.TrimEndingDirectorySeparator(g.OldFullPath) == FileUtils.SyncPath) // [1]
			s += $"\n\thas OldFullPath={FileUtils.SyncPath}";
		if (e.ChangeType is not (Created or Changed or Deleted or Renamed)) // [2]
			s += $"\n\tthe ChangeType:{e.ChangeType} is unrecognized";
		if (s == "")
			return false;
        LogUtils.PrintError($"Discarding the event:\n\t{e.AsString()}\nbecause:{s}");
		return true;
	}

	void HandleEvent(FileSystemEventArgs e)
	{
		if (e is RenamedEventArgs g)
		{
			var relPath = Path.GetRelativePath(FileUtils.SyncPath, g.FullPath);
			HandleEvent(new FileSystemEventArgs(Created, FileUtils.SyncPath, relPath));
			var oldRelPath = Path.GetRelativePath(FileUtils.SyncPath, g.OldFullPath);
			HandleEvent(new FileSystemEventArgs(Deleted, FileUtils.SyncPath, oldRelPath)); // [3]
			return;
		}
		if (!_rulesManager.IsAllowed(e.FullPath))
			return;
		var targetKind = FileUtils.TryGetTargetKind(e.FullPath);
		switch ((e.ChangeType, targetKind)) // [4] , [5]
		{
			case (Created, FileUtils.TargetKind.None):
			case (Changed, FileUtils.TargetKind.Directory):
			case (Changed, FileUtils.TargetKind.None):
			case (Deleted, FileUtils.TargetKind.File):
			case (Deleted, FileUtils.TargetKind.Directory):
				break;
			case (Created, FileUtils.TargetKind.File):
			case (Changed, FileUtils.TargetKind.File):
			case (Deleted, FileUtils.TargetKind.None):
			case (Deleted, null):
				_operationWriter.TryWrite(new AddPath(e.FullPath));
				break;
			case (Created, FileUtils.TargetKind.Directory):
			case (Created, null):
				TryWalkDirectory(e.FullPath);
				break;
			case (Changed, null):
				if (TryWalkDirectory(e.FullPath))
					LogUtils.PrintInfo("TryWalkDirectory() succeeded in (Changed, null)");
				break;
		}
	}

	bool TryWalkDirectory(string path)
	{
		_operationWriter.TryWrite(new AddPath(path));
		try
		{
			foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
			{
				var childPath = child.FullName;
				if (_rulesManager.IsAllowed(childPath))
				{
					if (child is DirectoryInfo)
						TryWalkDirectory(child.FullName);
					else
						_operationWriter.TryWrite(new AddPath(child.FullName));
				}
			}
		}
		catch (Exception e)
		{
			LogUtils.PrintError(e);
			return false;
		}
		return true;
	}
}

/*
	[0]
		The .NET 10 source code:
			https://github.com/dotnet/dotnet/blob/b0f34d51fccc69fd334253924abd8d6853fad7aa/src/runtime/src/libraries/System.IO.FileSystem.Watcher/src/System/IO/FileSystemEventArgs.cs
		shows that FullPath equals FileUtils.SyncPath (possibly with an additional trailing \ or /) if the constructor
		is passed "null" or an empty string as the argument for the "name" parameter.

	[1]
		Just like [0].

	[2]
		https://learn.microsoft.com/en-us/dotnet/api/system.io.watcherchangetypes?view=net-10.0#:~:text=This%20enumeration%20supports%20a%20bitwise%20combination%20of%20its%20member%20values

	[3]
		First the Created, then the Deleted. This ordering (which is preserved by the operationChannel and the db)
		ensures that first the file/directory at g.FullPath is uploaded, and only then the file/directory at g.OldFullPath
		is deleted. So there is always something on OneDrive.

	[4]
		If a Changed event "x" was induced by a change in the content of a directory, then at least a file/directory
		inside it has been created/changed/deleted/renamed. Each corresponding Created/Changed/Deleted/Renamed
		event will be enough to witness that internal change. So, "x" is useless. Note that if we ran TryWalkDirectory()
		on x.FullPath, then we may make the Syncer upload the whole directory content even if only a single admitted
		file changed (or even if zero admitted files changed).
		
	[5]
		When I first wrote the HandleEvent() method, I wanted to discard "e" if it was a Changed over a directory
		(see case 6) and [4]). This led to using PathKind. I then tackled all 12 possible combinations for better
		awareness.

		1) (Created, File)
			The "Created" may be about the File we just found, so we must TryWrite().

		2) (Created, Directory)
			Like 1).

		3) (Created, None)
			A deletion must have occurred after the creation. Neither the OS, the FileSystemWatcher or the execution of
			concurrent OnNotError()s (see Watcher.cs) guarantee that the Deleted event is processed after the Created
			event. Yet, in both cases "e" is useless.

		4) (Created, null)
			If e.FullPath identifies a directory, TryWalkDirectory() does the job. If it identifies a file,
			TryWalkDirectory() does the TryWrite(). If it identifies nothing, TryWalkDirectory() does an useless
			but not harfmul TryWrite().

		5) (Changed, File)
			Like 1).

		6) (Changed, Directory)
			"e" was emitted because of a file or directory change happening at e.FullPath. If it was the former,
			then a directory was either created at / renamed to e.FullPath after that change (since we just saw that
			e.FullPath identifies a directory). This resulted in a Created / Renamed event "f". Regardless of whether "f"
			is processed before or after "e" (see 3)), the event "e" is a witness of an outdated state and so it can be
			discarded. If it was the latter, then we can discard "e" as discussed in [4].

		7) (Changed, None)
			Like 3)

		8) (Changed, null)
			Like 4), but hoping that e.FullPath doesnt identify a directory (see 6)).
			I add a LogUtils.PrintInfo() just to have visibility on whether TryWalkDirectory() actually succeeds.

		9) (Deleted, File)
			If e.FullPath identifies a file, then a Created/Renamed happened on that path so "e" is useless.

		10) (Deleted, Directory)
			Like 9)

		11) (Deleted, None)
			Indeed we must TryWrite().

		12) (Deleted, null)
			If e.FullPath identifies a file or a directory, then a TryWrite() is useless but harmless.
			If e.FullPath identifies nothing, then a TryWrite() is required. So, we TryWrite().
*/