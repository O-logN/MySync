using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MySync.Data.Models;
using MySync.Utilities;

namespace MySync.Syncing;

class Requestor
{
    readonly HttpClient _httpClient;
    readonly string _signature; // [1]
    readonly Provider _provider;

    Requestor(string signature, Provider provider)
    {
        _httpClient = new HttpClient(new SocketsHttpHandler{PooledConnectionLifetime=TimeSpan.FromMinutes(10)}); // [2]
		_httpClient.Timeout = TimeSpan.FromSeconds(15);
        _signature = signature;
        _provider = provider;
    }

    internal static async Task<Requestor?> TryCreateAsync()
    {
        var signature = await FileUtils.TryReadFileAsync(FileUtils.SignaturePath);
        return signature is not null ? new Requestor(signature, await Provider.CreateAsync()) : null;
    }

    internal async Task<bool> TryUploadFileAsync(PathEntry pathEntry, CancellationToken cToken)
    {
        var accessToken = await _provider.TryGetAccessTokenAsync(cToken);
        if (accessToken is null) return false;

        var copyPath = Path.Combine(FileUtils.MySyncPath, pathEntry.Id.ToString()); // [3]
        try
        {
            File.Copy(pathEntry.Path, copyPath);
        }
        catch (Exception e)
        {
            LogUtils.PrintError($"Got {e.GetType()} with message:\n\t{e.Message}\non {pathEntry}");
            return false;
        }

        bool result = false;
        using var fs = await FileUtils.TryOpenFileAsync(copyPath, FileMode.Open, FileAccess.Read, cToken);
        if (fs is not null)
        {
            using var request = new HttpRequestMessage();
            request.Method = HttpMethod.Put;
            request.RequestUri = GetUri(pathEntry.Path, "Upload File");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Content = new StreamContent(fs);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var response = await TrySendAsync(request, cToken);
            if (response is not null)
            {
                if (response.IsSuccessStatusCode)
                {
                    LogUtils.PrintSuccess($"Uploaded the file at {Path.GetRelativePath(FileUtils.SyncPath, pathEntry.Path)}");
                    result = true;
                }
                else
                    LogUtils.PrintError(await response.Content.ReadAsStringAsync());
            }
            fs.Close();
        }

        File.SetAttributes(copyPath, FileAttributes.Normal); // [4], [5]
        File.Delete(copyPath);
        return result;
    }

    internal async Task<bool> TryCreateDirectoryAsync(PathEntry pathEntry, CancellationToken cToken)
    {
        var accessToken = await _provider.TryGetAccessTokenAsync(cToken);
        if (accessToken is null) return false;

        using var request = new HttpRequestMessage();
        request.Method = HttpMethod.Post;
        request.RequestUri = GetUri(pathEntry.Path, "Create Directory");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
		request.Content = new StringContent(
			JsonSerializer.Serialize(new {name = Path.GetFileName(pathEntry.Path), folder = new{}})
		);
		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await TrySendAsync(request, cToken);
        if (response is not null)
        {
            if (response.IsSuccessStatusCode)
            {
                LogUtils.PrintSuccess($"Created the directory at {Path.GetRelativePath(FileUtils.SyncPath, pathEntry.Path)}");
                return true;
            }
            LogUtils.PrintError(await response.Content.ReadAsStringAsync());
        }
        return false;
    }

    internal async Task<bool> TryDeleteAsync(PathEntry pathEntry, CancellationToken cToken)
    {
        var accessToken = await _provider.TryGetAccessTokenAsync(cToken);
        if (accessToken is null) return false;

        using var request = new HttpRequestMessage();
        request.Method = HttpMethod.Delete;
        request.RequestUri = GetUri(pathEntry.Path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await TrySendAsync(request, cToken);
        if (response is not null)
        {
            if (response.IsSuccessStatusCode)
            {
                LogUtils.PrintSuccess($"Deleted the file/directory at {Path.GetRelativePath(FileUtils.SyncPath, pathEntry.Path)}");
                return true;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) // [6]
                return true;
            LogUtils.PrintError(await response.Content.ReadAsStringAsync());
        }
        return false;
    }

	Uri GetUri(string path, string action = "")
	{
        var s = Path.GetRelativePath(FileUtils.SyncPath, path);
        s = Uri.EscapeDataString(s.Replace('\\', '/'));
        s += action switch
        {
            "Upload File" => ":/content",
            "Create Directory" => ":/children",
            _ => ""
        };
        return new Uri($"https://graph.microsoft.com/v1.0/me/drive/root:/Sync_{_signature}/{s}");
	}

	async Task<HttpResponseMessage?> TrySendAsync(HttpRequestMessage request, CancellationToken cToken) 
	{
		try
		{
            return await _httpClient.SendAsync(request, cToken);
        }
        catch (TimeoutException e)
        {
            if (e.InnerException is not null)
                LogUtils.PrintError(e.InnerException);
            else
                LogUtils.PrintError("Request timed out");
        }
		catch (OperationCanceledException)
        {
        }
        catch (HttpRequestException e)
        {
            LogUtils.PrintError(e);
        }
		return null;
	}
}

/*
    [1]
        If an instance of this program runs on a computer X, then it should write in a reserved OneDrive folder Y.

    [2]
		Relevant:
			https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/http/httpclient-guidelines#:~:text=across%20all%20platforms.-,DNS%20behavior,-HttpClient%20only%20resolves
			https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.timeout?view=net-10.0

    [3]
        Some programs are like this:
            "as long as you (the user) keep the file at some path P open in my window,
             FileUtils.TryOpenFileAsync() on P will return false."
        Copying the file and uploading the copy is a workaround.

    [4]
        If the source file is read-only, then the copy is read-only. If the copy is read-only, then File.Delete()
        throws an UnauthorizedAccessException.
    
    [5]
        From the docs of File.SetAttributes() and File.Delete() I dont see valid reasons for either to throw an exception here.

    [6]
        The user may create a file and, before it gets uploaded on OneDrive, delete it.
*/