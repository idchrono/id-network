using IdNet.Client.App;
using Xunit;

namespace IdNet.Tests;

/// <summary>plan windows-client-real-service: the service's argument file — the installer-generated service-args.json
/// must carry the client args VERBATIM (the join URL's & / % is exactly why the args live in a JSON file and not in
/// binPath), and every unusable file must fail with a clear, path-naming error the service runtime can print.</summary>
public class ServiceArgsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-service-args-{Guid.NewGuid():N}");

    public ServiceArgsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string WithJson(string json)
    {
        var path = Path.Combine(_dir, "service-args.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_RoundTrips_String_Args_Verbatim_Including_Url_Escapes()
    {
        Assert.Equal(
            new[] { "--config", "http://vps.example.com:8787/join/AbC&x=1%20y", "--web", "8788" },
            ServiceArgs.Load(WithJson("[\"--config\",\"http://vps.example.com:8787/join/AbC&x=1%20y\",\"--web\",\"8788\"]")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Missing_File_Names_The_Path_In_The_Error()
    {
        var path = Path.Combine(_dir, "absent.json");
        var ex = Assert.Throws<FileNotFoundException>(() => ServiceArgs.Load(path));
        Assert.Contains("service args file is missing", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Malformed_Json_Fails_With_A_Clear_Error()
    {
        var path = WithJson("{\"--config\":");
        var ex = Assert.Throws<FormatException>(() => ServiceArgs.Load(path));
        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Non_Array_Root_Fails_With_A_Clear_Error()
    {
        var path = WithJson("{\"--web\":\"off\"}");
        var ex = Assert.Throws<FormatException>(() => ServiceArgs.Load(path));
        Assert.Contains("JSON array of strings", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Non_String_Entries_Fail_With_A_Clear_Error()
    {
        var path = WithJson("[\"--web\",8788]");
        var ex = Assert.Throws<FormatException>(() => ServiceArgs.Load(path));
        Assert.Contains("entry 1 is not a string", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Empty_Array_Yields_No_Args()
    {
        Assert.Empty(ServiceArgs.Load(WithJson("[]")));
    }
}
