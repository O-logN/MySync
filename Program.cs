using MySync.Data;
using MySync.Data.Operations;
using MySync.Monitoring;
using MySync.Syncing;
using MySync.Utilities;

class Program // [0]
{
	static async Task Main()
	{
		_ = FileUtils.SyncPath; // [1]

		using var shutdownCts = new CancellationTokenSource();
		var (interactor, operationWriter) = Interactor.Create();
		using var observer = await Observer.TryCreateAsync(operationWriter);
		if (observer is null) return;
		using var syncer = await Syncer.TryCreateAsync(operationWriter);
		if (syncer is null) return;

		var interactorTask = interactor.RunAsync(); // [2]
		var observerTask = observer.RunAsync(shutdownCts.Token);
		var syncerTask = syncer.RunAsync(shutdownCts.Token);

		operationWriter.TryWrite(new InitDb());
		LogUtils.PrintInfo("Enter \"h\" to print the menu.");
		while (!shutdownCts.Token.IsCancellationRequested)
		{
			switch (Console.ReadLine())
			{
				case "h":
					LogUtils.PrintInfo("\n"+
					"""
						h -> print menu
						s -> skip Syncer's initial delay
						q -> quit
					""");
					break;
				
				case "s":
					syncer.SkipInitialDelay();
					break;
			
				case "q":
					shutdownCts.Cancel();
					await observerTask;
					await syncerTask;
					operationWriter.Complete();
					await interactorTask;
					break;
			}
		}
		if (LogUtils.WasPrintErrorCalled)
		{
			Console.WriteLine("Type any key to quit");
			Console.ReadKey();
		}
	}
}

/*
	[0]
		In this code I tend to use the "TryDoSomething()" pattern, with the callee logging (the error) and returning
		either null or false to the caller if an error occurs. If the caller only needs to know the result, or that
		an error occurred but not which in particular, then I think the code benefits from this pattern.

	[1]
		Triggering the initialization of FileUtils' properties, so that if a TypeInitialization exception is
		to be thrown, then now is the moment. I chose to let each class access those properties because I believe
		it makes the code leaner, even though "less reusable".
	
	[2]
		In each RunAsync() call, the main thread performs little to no work before resuming the workflow in Program.cs.
		This ensures that the program responds to user input in a timely manner.
*/