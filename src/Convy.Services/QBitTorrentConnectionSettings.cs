using Microsoft.Extensions.Options;

namespace Convy.Services
{
    public class QBitTorrentConnectionSettings
    {
        public string? Username { get; set; }

        public string? Password { get; set; }

        public string? Url { get; set; }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(Url);
    }

    public class ValidateQBitTorrentConnectionSettings : IValidateOptions<QBitTorrentConnectionSettings>
    {
        public ValidateOptionsResult Validate(string? name, QBitTorrentConnectionSettings options)
        {
            if (!options.IsConfigured)
            {
                return ValidateOptionsResult.Success;
            }

            var errors = new List<string>();

            if (!Uri.TryCreate(options.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("Url must be a valid HTTP or HTTPS absolute URI.");
            }

            if (string.IsNullOrWhiteSpace(options.Username))
            {
                errors.Add("Username is required when QBitTorrent:Url is configured.");
            }

            return errors.Count > 0
                ? ValidateOptionsResult.Fail(errors)
                : ValidateOptionsResult.Success;
        }
    }
}
