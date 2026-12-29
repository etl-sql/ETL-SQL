using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the DOCKER RUN statement, initializing and starting a new Docker container.
/// </summary>
public class DockerStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    private readonly IConfiguration? _config;
    public Type SupportedStatementType => typeof(DockerStatement);

    public DockerStatementHandler(ILogger logger, IConfiguration? config = null)
    {
        _logger = logger;
        _config = config;
    }

    /// <summary>Executes the DOCKER RUN statement, resolving the image and starting the container.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        if (statement is not DockerStatement dockerStmt) return;


        var imageName = (await context.EvaluateOperand(dockerStmt.ImageName, new Data.Row()))?.ToString();

        if (string.IsNullOrEmpty(imageName))
        {
            throw new ExecutionException("Docker image name cannot be null or empty.");
        }

        // Image approval — checked before any action (including WHAT IF) so a denied
        // image is reported deterministically without touching Docker.
        ETL_SQL.Core.Governance.ProcessPolicyRules.EnforceDockerImage(context, imageName, _config);

        // Start the container and track it in the evaluator's manager
        _logger.WriteLine($"Initializing Docker container: {imageName} with alias {dockerStmt.Alias ?? "none"}...", ConsoleColor.Cyan);

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would start Docker container: {imageName}", ConsoleColor.Yellow);
            return;
        }

        await context.DockerManager.StartContainer(DockerScope.For(context), imageName, dockerStmt.Alias, context.CancellationToken);

        _logger.WriteLine($"Docker container started: {imageName}", ConsoleColor.Green);
    }
}
