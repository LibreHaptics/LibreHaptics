// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;

namespace LibreHaptics.Creator.Core.History
{
    /// <summary>
    /// Generic command wrapping an undoable operation tracked by <see cref="HistoryManager"/>.
    /// </summary>
    public sealed class DelegateCommand : IUndoableCommand
    {
        private readonly Action _execute;
        private readonly Action _undo;

        public DelegateCommand(string description, Action execute, Action undo)
        {
            Description = description ?? throw new ArgumentNullException(nameof(description));
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _undo = undo ?? throw new ArgumentNullException(nameof(undo));
        }

        public string Description { get; }
        public void Execute() => _execute();
        public void Undo() => _undo();
    }

    /// <summary>
    /// Composite command that executes a list of sub-commands as a single atomic Undo/Redo step.
    /// </summary>
    public sealed class CompositeCommand : IUndoableCommand
    {
        private readonly IReadOnlyList<IUndoableCommand> _commands;

        public CompositeCommand(string description, IReadOnlyList<IUndoableCommand> commands)
        {
            Description = description ?? throw new ArgumentNullException(nameof(description));
            _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        }

        public string Description { get; }

        public void Execute()
        {
            for (int i = 0; i < _commands.Count; i++)
            {
                _commands[i].Execute();
            }
        }

        public void Undo()
        {
            for (int i = _commands.Count - 1; i >= 0; i--)
            {
                _commands[i].Undo();
            }
        }
    }

    /// <summary>
    /// Command that adds a layer to the layer collection.
    /// </summary>
    public sealed class AddLayerCommand : IUndoableCommand
    {
        private readonly System.Collections.ObjectModel.ObservableCollection<LibreHaptics.Core.LHFX.Models.LhfxLayer> _layers;
        private readonly LibreHaptics.Core.LHFX.Models.LhfxLayer _layer;
        private readonly Action<LibreHaptics.Core.LHFX.Models.LhfxLayer?> _select;

        public AddLayerCommand(
            System.Collections.ObjectModel.ObservableCollection<LibreHaptics.Core.LHFX.Models.LhfxLayer> layers,
            LibreHaptics.Core.LHFX.Models.LhfxLayer layer,
            Action<LibreHaptics.Core.LHFX.Models.LhfxLayer?> select)
        {
            _layers = layers ?? throw new ArgumentNullException(nameof(layers));
            _layer = layer ?? throw new ArgumentNullException(nameof(layer));
            _select = select ?? throw new ArgumentNullException(nameof(select));
        }

        public string Description => $"Added layer {_layer.Id}";
        public void Execute()
        {
            _layers.Add(_layer);
            _select(_layer);
        }

        public void Undo()
        {
            _layers.Remove(_layer);
            _select(_layers.Count > 0 ? _layers[^1] : null);
        }
    }

    /// <summary>
    /// Command that removes a layer from the collection.
    /// </summary>
    public sealed class RemoveLayerCommand : IUndoableCommand
    {
        private readonly System.Collections.ObjectModel.ObservableCollection<LibreHaptics.Core.LHFX.Models.LhfxLayer> _layers;
        private readonly LibreHaptics.Core.LHFX.Models.LhfxLayer _layer;
        private readonly int _index;
        private readonly Action<LibreHaptics.Core.LHFX.Models.LhfxLayer?> _select;

        public RemoveLayerCommand(
            System.Collections.ObjectModel.ObservableCollection<LibreHaptics.Core.LHFX.Models.LhfxLayer> layers,
            LibreHaptics.Core.LHFX.Models.LhfxLayer layer,
            int index,
            Action<LibreHaptics.Core.LHFX.Models.LhfxLayer?> select)
        {
            _layers = layers ?? throw new ArgumentNullException(nameof(layers));
            _layer = layer ?? throw new ArgumentNullException(nameof(layer));
            _index = Math.Clamp(index, 0, layers.Count - 1);
            _select = select ?? throw new ArgumentNullException(nameof(select));
        }

        public string Description => $"Removed layer {_layer.Id}";
        public void Execute()
        {
            _layers.Remove(_layer);
            _select(_layers.Count > 0 ? _layers[Math.Min(_index, _layers.Count - 1)] : null);
        }

        public void Undo()
        {
            if (_layers.Contains(_layer)) return;
            int idx = Math.Min(_index, _layers.Count);
            _layers.Insert(idx, _layer);
            _select(_layer);
        }
    }

    /// <summary>
    /// Command that updates a layer property or parameter (ADSR / intensity).
    /// </summary>
    public sealed class ModifyLayerValueCommand : IUndoableCommand
    {
        private readonly LibreHaptics.Core.LHFX.Models.LhfxLayer _layer;
        private readonly string _property;
        private readonly object _oldValue;
        private readonly object _newValue;

        public ModifyLayerValueCommand(string description, LibreHaptics.Core.LHFX.Models.LhfxLayer layer, string property, object oldValue, object newValue)
        {
            Description = description ?? "Change";
            _layer = layer ?? throw new ArgumentNullException(nameof(layer));
            _property = property ?? throw new ArgumentNullException(nameof(property));
            _oldValue = oldValue!;
            _newValue = newValue!;
        }

        public string Description { get; }

        public void Execute() => Apply(_newValue);
        public void Undo() => Apply(_oldValue);

        private void Apply(object value)
        {
            switch (_property)
            {
                case "Id": _layer.Id = (string)value; break;
                case "Modality": _layer.Modality = (string)value; break;
                case "Enabled": _layer.Enabled = (bool)value; break;
                case "TimeOffsetMs": _layer.TimeOffsetMs = Convert.ToSingle(value); break;
                case "IsMuted": _layer.IsMuted = (bool)value; break;
                case "IsSolo": _layer.IsSolo = (bool)value; break;
                case "ZoneHint": _layer.ZoneHint = (string?)value; break;
                case "DeviceFilter":
                    _layer.DeviceFilter = value is List<string> list && list.Count > 0
                        ? new List<string>(list)
                        : null;
                    break;
                case "Envelope.AttackMs":
                    _layer.Envelope ??= new LibreHaptics.Core.LHFX.Models.LhfxEnvelope();
                    _layer.Envelope.AttackMs = Convert.ToSingle(value);
                    break;
                case "Envelope.DecayMs":
                    _layer.Envelope ??= new LibreHaptics.Core.LHFX.Models.LhfxEnvelope();
                    _layer.Envelope.DecayMs = Convert.ToSingle(value);
                    break;
                case "Envelope.SustainLevel":
                    _layer.Envelope ??= new LibreHaptics.Core.LHFX.Models.LhfxEnvelope();
                    _layer.Envelope.SustainLevel = Convert.ToSingle(value);
                    break;
                case "Envelope.ReleaseMs":
                    _layer.Envelope ??= new LibreHaptics.Core.LHFX.Models.LhfxEnvelope();
                    _layer.Envelope.ReleaseMs = Convert.ToSingle(value);
                    break;
                case "Envelope.CurveType":
                    _layer.Envelope ??= new LibreHaptics.Core.LHFX.Models.LhfxEnvelope();
                    _layer.Envelope.CurveType = (string)value;
                    break;
                default:
                    if (value == null)
                    {
                        _layer.Parameters?.Remove(_property);
                    }
                    else
                    {
                        _layer.Parameters ??= new Dictionary<string, object>();
                        _layer.Parameters[_property] = value;
                    }
                    break;
            }
        }
    }
}
