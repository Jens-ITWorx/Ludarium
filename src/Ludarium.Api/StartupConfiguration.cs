using Npgsql;

namespace Ludarium.Api;

/// <summary>
/// The configuration checks the API runs before it builds its host. The container entrypoint runs the
/// same checks through <see cref="ValidateArgument"/> before it starts PostgreSQL, so a bad deployment
/// environment fails fast with <see cref="ConfigurationErrorExitCode"/> instead of crash-looping after
/// the database has started. No check opens a connection or touches the database.
/// </summary>
public static class StartupConfiguration
{
    public const string ValidateArgument = "--validate-config";

    /// <summary>EX_CONFIG from sysexits.h: the configuration is unusable, so restarting cannot help.</summary>
    public const int ConfigurationErrorExitCode = 78;

    public const string MissingConnectionString = "A Ludarium PostgreSQL connection string is required.";
    public const string InvalidConnectionString = "The Ludarium PostgreSQL connection string is malformed or names no host.";
    public const string UnacceptableAdminToken = "LUDARIUM_ADMIN_TOKEN must be a non-placeholder secret of at least 32 characters.";
    public const string DataRootInsideSource = "LUDARIUM_DATA_ROOT points into the Ludarium source checkout. Move the data directory outside the checkout, set LUDARIUM_DATA_ROOT to it and deploy again.";

    /// <summary>
    /// A file the repository commits at <c>deploy/data/app/</c>. Finding it in the application data
    /// directory proves the data root is the checkout's own <c>deploy/data</c>, where a source sync or
    /// clean could remove the database (ADR 0085).
    /// </summary>
    public const string SourceCheckoutMarker = ".ludarium-source-checkout";

    private const string DevelopmentConnectionString = "Host=localhost;Database=ludarium;Username=ludarium;Password=ludarium";

    public static bool IsValidationRequest(IEnumerable<string> args) =>
        args.Contains(ValidateArgument, StringComparer.Ordinal);

    /// <summary>The host arguments without the validation switch, which the host itself does not know.</summary>
    public static string[] HostArguments(IEnumerable<string> args) =>
        args.Where(argument => !string.Equals(argument, ValidateArgument, StringComparison.Ordinal)).ToArray();

    public static string? ResolveConnectionString(IConfiguration configuration, bool isDevelopment)
    {
        var connection = configuration.GetConnectionString("Ludarium") ?? configuration["LUDARIUM_DATABASE:CONNECTIONSTRING"];
        return string.IsNullOrWhiteSpace(connection) && isDevelopment ? DevelopmentConnectionString : connection;
    }

    /// <summary>
    /// Every reason the configuration cannot start Ludarium. Messages never echo configured values,
    /// because they reach container logs.
    /// </summary>
    public static IReadOnlyList<string> Validate(IConfiguration configuration, bool isDevelopment, string? dataDirectory = null)
    {
        var errors = new List<string>();
        var connection = ResolveConnectionString(configuration, isDevelopment);
        if (string.IsNullOrWhiteSpace(connection))
            errors.Add(MissingConnectionString);
        else if (!NamesAHost(connection))
            errors.Add(InvalidConnectionString);
        if (!isDevelopment && !AdminTokenPolicy.IsAcceptableConfiguration(configuration["LUDARIUM_ADMIN_TOKEN"]))
            errors.Add(UnacceptableAdminToken);
        if (!isDevelopment && File.Exists(Path.Combine(dataDirectory ?? Path.Combine(AppContext.BaseDirectory, "data"), SourceCheckoutMarker)))
            errors.Add(DataRootInsideSource);
        return errors;
    }

    private static bool NamesAHost(string connection)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connection).Host);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }
}
