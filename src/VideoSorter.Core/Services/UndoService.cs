using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;

namespace VideoSorter.Core.Services;

// Implements spec §4.10: Undo/Redo - Session-scoped undo/redo manager backing in-memory undo stack while underlying journal stays durable in SQLite
public class UndoService
{
    private readonly Stack<IFileCommand> _undoStack = new();
    private readonly Stack<IFileCommand> _redoStack = new();

    // Implements spec §4.10: Undo/Redo - Indicates whether an operation is available to undo
    public bool CanUndo => _undoStack.Count > 0;

    // Implements spec §4.10: Undo/Redo - Indicates whether an operation is available to redo
    public bool CanRedo => _redoStack.Count > 0;

    // Implements spec §4.10: Undo/Redo - Gets current count of undoable operations in session stack
    public int UndoCount => _undoStack.Count;

    // Implements spec §4.10: Undo/Redo - Gets current count of redoable operations in session stack
    public int RedoCount => _redoStack.Count;

    // Implements spec §4.10: Undo/Redo - Pushes executed command onto undo stack and clears redo stack
    public void PushCommand(IFileCommand command)
    {
        if (command == null) throw new ArgumentNullException(nameof(command));
        _undoStack.Push(command);
        _redoStack.Clear();
    }

    // Implements spec §4.10: Undo/Redo - Undoes top operation from session stack and pushes to redo stack
    public async Task<CommandResult> UndoAsync()
    {
        if (!CanUndo)
        {
            return CommandResult.Failure("Nothing to undo.");
        }

        var command = _undoStack.Pop();
        CommandResult result;
        try
        {
            // IFileCommand.Undo is synchronous and moves files, so awaiting it on a worker is the
            // only thing keeping a 5k-file undo from freezing the window for its whole duration.
            result = await Task.Run(command.Undo);
        }
        catch (Exception ex)
        {
            result = CommandResult.Failure($"Undo failed: {ex.Message}");
        }

        if (result.IsSuccess || result.SucceededCount > 0)
        {
            _redoStack.Push(command);
        }

        return result;
    }

    // Implements spec §4.10: Undo/Redo - Re-executes top operation from redo stack and pushes to undo stack
    public async Task<CommandResult> RedoAsync(IProgress<TransferProgressReport>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!CanRedo)
        {
            return CommandResult.Failure("Nothing to redo.");
        }

        var command = _redoStack.Pop();
        CommandResult result;
        try
        {
            result = await command.ExecuteAsync(progress, cancellationToken);
        }
        catch (Exception ex)
        {
            result = CommandResult.Failure($"Redo failed: {ex.Message}");
        }

        if (result.IsSuccess || result.SucceededCount > 0)
        {
            _undoStack.Push(command);
        }

        return result;
    }

    // Implements spec §4.10: Undo/Redo - Clears both in-session undo and redo stacks
    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
    }

    // Implements spec §4.10: Undo/Redo - Peeks next command available on undo stack
    public IFileCommand? PeekUndo() => CanUndo ? _undoStack.Peek() : null;

    // Implements spec §4.10: Undo/Redo - Peeks next command available on redo stack
    public IFileCommand? PeekRedo() => CanRedo ? _redoStack.Peek() : null;
}
