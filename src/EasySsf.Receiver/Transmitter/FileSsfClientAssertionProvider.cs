namespace EasySsf.Receiver.Transmitter;

/// <summary>
/// <see cref="ISsfClientAssertionProvider"/> that reads the assertion from a file, such as the
/// projected service account token of a Kubernetes pod (<c>/var/run/secrets/tokens/&lt;name&gt;</c>).
/// The file is read for every token request, as the platform replaces the token before it expires.
/// </summary>
public sealed class FileSsfClientAssertionProvider : ISsfClientAssertionProvider
{
    private readonly string _file;

    /// <param name="file">the path of the file that holds the JWT and nothing else; it need not exist yet</param>
    public FileSsfClientAssertionProvider(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        _file = file;
    }

    /// <exception cref="IOException">if the file cannot be read</exception>
    /// <exception cref="InvalidOperationException">if the file is empty</exception>
    public async ValueTask<string?> GetClientAssertionAsync(CancellationToken cancellationToken = default)
    {
        string assertion = (await File.ReadAllTextAsync(_file, cancellationToken).ConfigureAwait(false)).Trim();
        if (assertion.Length == 0)
        {
            throw new InvalidOperationException("The client assertion file " + _file + " is empty");
        }
        return assertion;
    }

    public override string ToString()
    {
        return "client assertion file " + _file;
    }
}
