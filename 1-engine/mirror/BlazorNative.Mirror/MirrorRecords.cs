using System;
using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// The names a connection has defined (<see cref="MirrorEncoding"/>: <c>DefineName</c>, the next index from 0), by the
    /// document's atom: a name is defined in the message that first uses it, and named by index after.
    /// </summary>
    internal sealed class MirrorNameTable(AtomTable atoms)
    {
        private int[] _indexByAtom = new int[64];                   // by atom: its index + 1, once defined
        private string[] _names = new string[64];                   // by index

        /// <summary>The names defined so far: indices 0 to Count - 1.</summary>
        public int Count { get; private set; }

        public string this[int index] => _names[index];

        /// <summary>The atom's index, its <c>DefineName</c> written into <paramref name="writer"/> first if it is new.</summary>
        public int Index(MirrorWriter writer, int atom)
        {
            if (atom >= _indexByAtom.Length)
                Array.Resize(ref _indexByAtom, Math.Max(_indexByAtom.Length * 2, atom + 1));
            if (_indexByAtom[atom] == 0)
            {
                string name = atoms.Name(atom);
                writer.Op(MirrorOp.DefineName);
                writer.String(name);
                if (Count == _names.Length)
                    Array.Resize(ref _names, Count * 2);
                _names[Count] = name;
                _indexByAtom[atom] = ++Count;
            }
            return _indexByAtom[atom] - 1;
        }

        /// <summary>Forgets every name: the next connection on the same document starts from none.</summary>
        public void Clear()
        {
            Array.Clear(_indexByAtom);
            Array.Clear(_names, 0, Count);
            Count = 0;
        }
    }

    /// <summary>The feed's records as batch records (<see cref="MirrorEncoding"/>'s list), one at a time.</summary>
    internal static class MirrorRecords
    {
        public static bool IsControlState(MutationKind kind)
            => kind is MutationKind.SetValue or MutationKind.Check or MutationKind.Uncheck or MutationKind.Select or MutationKind.ChooseOption;

        public static void Write(MirrorWriter writer, in Mutation record, MirrorNameTable names)
        {
            switch (record.Kind)
            {
                case MutationKind.CreateElement:
                {
                    int name = names.Index(writer, record.Name);
                    writer.Op(MirrorOp.CreateElement);
                    writer.UInt(record.Node);
                    writer.UInt(name);
                    break;
                }
                case MutationKind.CreateText or MutationKind.CreateComment:
                    writer.Op(record.Kind == MutationKind.CreateText ? MirrorOp.CreateText : MirrorOp.CreateComment);
                    writer.UInt(record.Node);
                    writer.String(record.Value);
                    break;
                case MutationKind.Insert:
                    writer.Op(MirrorOp.Insert);
                    writer.UInt(record.Node);
                    writer.UInt(record.Parent);
                    writer.UInt(record.Other);
                    break;
                case MutationKind.Remove:
                    writer.Op(MirrorOp.Remove);
                    writer.UInt(record.Node);
                    break;
                case MutationKind.SetAttribute:
                {
                    int name = names.Index(writer, record.Name);
                    writer.Op(MirrorOp.SetAttribute);
                    writer.UInt(record.Node);
                    writer.UInt(name);
                    writer.String(record.Value);
                    break;
                }
                case MutationKind.RemoveAttribute:
                {
                    int name = names.Index(writer, record.Name);
                    writer.Op(MirrorOp.RemoveAttribute);
                    writer.UInt(record.Node);
                    writer.UInt(name);
                    break;
                }
                case MutationKind.SetText or MutationKind.SetValue:
                    writer.Op(record.Kind == MutationKind.SetText ? MirrorOp.SetText : MirrorOp.SetValue);
                    writer.UInt(record.Node);
                    writer.String(record.Value);
                    break;
                case MutationKind.Check or MutationKind.Uncheck:
                    writer.Op(record.Kind == MutationKind.Check ? MirrorOp.Check : MirrorOp.Uncheck);
                    writer.UInt(record.Node);
                    break;
                case MutationKind.Select:
                    writer.Op(MirrorOp.Select);
                    writer.UInt(record.Node);
                    writer.UInt(record.Anchor);
                    writer.UInt(record.Focus);
                    break;
                case MutationKind.ChooseOption:
                    writer.Op(MirrorOp.ChooseOption);
                    writer.UInt(record.Node);
                    writer.UInt(record.Other);
                    break;
                case MutationKind.Release:
                    writer.Op(MirrorOp.Release);
                    writer.UInt(record.Node);
                    break;
            }
        }
    }
}
