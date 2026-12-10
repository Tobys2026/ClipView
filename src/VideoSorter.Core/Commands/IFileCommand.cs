using System;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4: Sorting - Common interface for reversible command objects
public interface IFileCommand
{
    long? LogId { get; }
    string OperationType { get; }
    CommandResult Execute();
    Task<CommandResult> ExecuteAsync(IProgress<TransferProgressReport>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(Execute());
    CommandResult Undo();
}
