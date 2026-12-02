using System.Text.RegularExpressions;
using AV.Orch.Core.Abstractions;
using AV.Orch.Core.Models;
using AV.Orch.Providers.Common;
using AV.Orch.Security;

namespace AV.Orch.Providers.Bedrock;

public sealed class AmazonErgoAdapter : IAiProviderAdapter
{
    public const string BedrockApiKeysConsoleUrl = "https://console.aws.amazon.com/bedrock/home#/api-keys";
    private static readonly Regex SemVerRegex = new(@"(?<ver>\d+\.\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private readonly IProcessRunner _processRunner;
    private readonly IFileSystem _fileSystem;
    private readonly IEnvironmentProvider _environment;
    private readonly IConfigurationBackupService _backupService;
    private readonly IMcpStdioProbe _mcpProbe;
    private readonly IAppLogger _logger;

    public ProviderId ProviderId => ProviderId.AmazonErgo;
    public string DisplayName => "Amazon Ergo (Bedrock)";
    public string VendorName => "Amazon AWS";
    public string ServerEntryName => "pyrevit";

    public AmazonErgoAdapter(
        IProcessRunner processRunner,
        IFileSystem fileSystem,
        IEnvironmentProvider environment,
        IConfigurationBackupService backupService,
        IMcpStdioProbe mcpProbe,
        IAppLogger logger)
    {
        _processRunner = processRunner;
        _fileSystem = fileSystem;
        _environment = environment;
        _backupService = backupService;
        _mcpProbe = mcpProbe;
        _logger = logger;
    }

    public string GetUserConfigPath()
    {
        var codexHome = _environment.GetEnvironmentVariable("CODEX_HOME");
        return !string.IsNullOrWhiteSpace(codexHome)
            ? Path.Combine(codexHome, "config.toml")
            : Path.Combine(_environment.UserProfileDirectory, ".codex", "config.toml");
    }

    private string ResolveRegion()
    {
        var raw = _environment.GetEnvironmentVariable("AWS_BEDROCK_REGION")
            ?? _environment.GetEnvironmentVariable("AWS_REGION");
        return TomlMcpConfigHelper.IsValidAwsRegion(raw)
            ? raw!.Trim().ToLowerInvariant()
            : TomlMcpConfigHelper.DefaultBedrockRegion;
    }

    private string ResolveModel() =>
        TomlMcpConfigHelper.NormalizeAmazonErgoModel(_environment.GetEnvironmentVariable("AWS_BEDROCK_ERGO_MODEL"));

    public async Task<ProviderDetectionResult> DetectInstallationAsync(CancellationToken cancellationToken = default)
    {
        var exePath = await _processRunner.FindExecutableInPathAsync("codex", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new ProviderDetectionResult(
                ProviderId,
                InstallationStatus.NotInstalled,
                null,
                null,
                "Codex CLI ('codex', @openai/codex) was not found on PATH. Amazon Ergo 1.0 connects via Codex CLI Responses API.",
                IsSupportedVersion: false);
        }

        var pathCheck = PathValidator.ValidateLocalExecutablePath(exePath);
        if (!pathCheck.Succeeded)
        {
            return new ProviderDetectionResult(
                ProviderId,
                InstallationStatus.InvalidPath,
                exePath,
                null,
                pathCheck.Message,
                IsSupportedVersion: false);
        }

        var version = await GetInstalledVersionAsync(cancellationToken).ConfigureAwait(false);
        return new ProviderDetectionResult(
            ProviderId,
            InstallationStatus.Installed,
            exePath,
            version,
            $"Codex CLI {(version ?? "(version unknown)")} detected at '{exePath}' (Amazon Ergo 1.0 Bedrock profile ready).",
            IsSupportedVersion: true);
    }

    public async Task<string?> GetInstalledVersionAsync(CancellationToken cancellationToken = default)
    {
        var res = await _processRunner.RunAsync("codex", new[] { "--version" }, timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!res.Succeeded)
        {
            return null;
        }

        var match = SemVerRegex.Match(res.StandardOutput);
        return match.Success ? match.Groups["ver"].Value : res.StandardOutput.Trim();
    }

    public async Task<ProviderAuthResult> CheckAuthenticationAsync(CancellationToken cancellationToken = default)
    {
        var detection = await DetectInstallationAsync(cancellationToken).ConfigureAwait(false);
        if (detection.Status != InstallationStatus.Installed || string.IsNullOrWhiteSpace(detection.ExecutablePath))
        {
            return new ProviderAuthResult(
                ProviderId,
                AuthenticationStatus.CliUnavailable,
                "Install Codex CLI (@openai/codex) before configuring Amazon Ergo (Bedrock).",
                "npm i -g @openai/codex");
        }

        var token = _environment.GetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK");
        var region = ResolveRegion();
        if (!string.IsNullOrWhiteSpace(token))
        {
            return new ProviderAuthResult(
                ProviderId,
                AuthenticationStatus.Authenticated,
                $"Authenticated via AWS_BEARER_TOKEN_BEDROCK (Region: {region}, Model: {ResolveModel()}).",
                BedrockApiKeysConsoleUrl,
                AccountHint: $"Bedrock ({region})");
        }

        return new ProviderAuthResult(
            ProviderId,
            AuthenticationStatus.NotAuthenticated,
            "AWS_BEARER_TOKEN_BEDROCK is not set. Create a Bedrock API key in the AWS Console and set AWS_BEARER_TOKEN_BEDROCK and AWS_REGION.",
            BedrockApiKeysConsoleUrl);
    }

    public Task<OperationResult> BeginProviderLoginAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(OperationResult.Ok(
            $"Create a Bedrock API key at {BedrockApiKeysConsoleUrl}, then set AWS_BEARER_TOKEN_BEDROCK and AWS_REGION={ResolveRegion()} in your user environment."));
    }

    public Task<ProviderRegistrationState> GetRegistrationStateAsync(CancellationToken cancellationToken = default)
    {
        var configPath = GetUserConfigPath();
        return Task.FromResult(TomlMcpConfigHelper.InspectAmazonErgoProfile(_fileSystem, configPath, ServerEntryName));
    }

    public Task<OperationResult> InstallMcpRegistrationAsync(string pyRevitExecutablePath, int? revitYear = null, CancellationToken cancellationToken = default)
    {
        var pathCheck = PathValidator.ValidateLocalExecutablePath(pyRevitExecutablePath);
        if (!pathCheck.Succeeded)
        {
            return Task.FromResult(pathCheck);
        }

        var configPath = GetUserConfigPath();
        var args = revitYear.HasValue
            ? new[] { "mcp", $"--revit={revitYear.Value}" }
            : new[] { "mcp" };

        var upsert = TomlMcpConfigHelper.UpsertAmazonErgoProfile(
            _fileSystem,
            _backupService,
            configPath,
            ServerEntryName,
            pyRevitExecutablePath,
            args,
            ResolveRegion(),
            ResolveModel());

        if (upsert.Succeeded)
        {
            _logger.Info("AmazonErgoAdapter", $"Registered Amazon Ergo Bedrock profile and pyRevit MCP in '{configPath}'.");
        }

        return Task.FromResult(upsert);
    }

    public Task<OperationResult> RemoveMcpRegistrationAsync(CancellationToken cancellationToken = default)
    {
        var configPath = GetUserConfigPath();
        var res = TomlMcpConfigHelper.RemoveAmazonErgoProfile(_fileSystem, _backupService, configPath);
        if (res.Succeeded)
        {
            _logger.Info("AmazonErgoAdapter", "Removed Amazon Ergo Bedrock profile from Codex config.toml.");
        }

        return Task.FromResult(res);
    }

    public async Task<OperationResult> ValidateConnectionAsync(string pyRevitExecutablePath, CancellationToken cancellationToken = default)
    {
        var detection = await DetectInstallationAsync(cancellationToken).ConfigureAwait(false);
        if (detection.Status != InstallationStatus.Installed)
        {
            return OperationResult.Fail("Codex CLI (@openai/codex) is not installed.", "CLI_NOT_FOUND");
        }

        var reg = await GetRegistrationStateAsync(cancellationToken).ConfigureAwait(false);
        if (reg.Status != RegistrationStatus.Registered || string.IsNullOrWhiteSpace(reg.RegisteredCommand))
        {
            return OperationResult.Fail($"Amazon Ergo Bedrock MCP registration is not active ({reg.Status}).", "NOT_REGISTERED");
        }

        var probe = await _mcpProbe.ProbeInitializeAndToolsAsync(reg.RegisteredCommand, reg.RegisteredArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!probe.Succeeded)
        {
            return probe;
        }

        return OperationResult.Ok("Amazon Ergo (Bedrock) profile and pyRevit stdio MCP server validated.");
    }

    public async Task<OperationResult> RepairRegistrationAsync(string pyRevitExecutablePath, int? revitYear = null, CancellationToken cancellationToken = default)
    {
        var configPath = GetUserConfigPath();
        var state = await GetRegistrationStateAsync(cancellationToken).ConfigureAwait(false);
        if (state.Status == RegistrationStatus.CorruptConfig)
        {
            var backup = _backupService.CreateBackup(configPath, "amazon-ergo");
            _fileSystem.WriteAllText(configPath, string.Empty);
            _logger.Warn("AmazonErgoAdapter", $"Backed up corrupt Codex config.toml to '{backup.BackupPath}' and initialized clean file.");
        }

        return await InstallMcpRegistrationAsync(pyRevitExecutablePath, revitYear, cancellationToken).ConfigureAwait(false);
    }
}
