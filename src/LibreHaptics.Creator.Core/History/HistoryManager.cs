// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;

namespace LibreHaptics.Creator.Core.History
{
    public interface IUndoableCommand
    {
        string Description { get; }
        void Execute();
        void Undo();
    }

    /// <summary>
    /// Non-destructive Undo/Redo command history engine with a buffer of up to 256 steps.
    /// Protects the creator's work against accidental loss of changes.
    /// </summary>
    public sealed class HistoryManager
    {
        public const int MaxHistoryDepth = 256;

        private readonly List<IUndoableCommand> _undoStack = new();
        private readonly Stack<IUndoableCommand> _redoStack = new();

        public event EventHandler? HistoryChanged;

        public bool CanUndo => _undoStack.Count > 0;
        public bool CanRedo => _redoStack.Count > 0;

        public string NextUndoDescription => CanUndo ? _undoStack[^1].Description : string.Empty;
        public string NextRedoDescription => CanRedo ? _redoStack.Peek().Description : string.Empty;

        public void ExecuteCommand(IUndoableCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);

            command.Execute();
            _undoStack.Add(command);
            _redoStack.Clear();

            if (_undoStack.Count > MaxHistoryDepth)
            {
                _undoStack.RemoveAt(0); // Drop oldest state to bound RAM usage
            }

            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Undo()
        {
            if (!CanUndo) return;

            var command = _undoStack[^1];
            command.Undo();
            _undoStack.RemoveAt(_undoStack.Count - 1);
            _redoStack.Push(command);

            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Redo()
        {
            if (!CanRedo) return;

            var command = _redoStack.Peek();
            command.Execute();
            _redoStack.Pop();
            _undoStack.Add(command);
            if (_undoStack.Count > MaxHistoryDepth)
            {
                _undoStack.RemoveAt(0);
            }

            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Clear()
        {
            _undoStack.Clear();
            _redoStack.Clear();
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
