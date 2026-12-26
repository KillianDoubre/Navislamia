using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Navislamia.Game.Services;

/// <summary>
/// The skills a character learned, and their levels. They are read by the combat loop, the casts, the creatures and the save
/// while a request learns one: a write replaces the whole table, so a reader keeps the one it began with and needs no lock.
/// </summary>
public sealed class LearnedSkills : IReadOnlyDictionary<int, byte>
{
    private readonly Lock _writing = new();
    private volatile Dictionary<int, byte> _skills = new();

    public byte this[int skillId]
    {
        get => _skills[skillId];
        set
        {
            lock (_writing) _skills = new Dictionary<int, byte>(_skills) { [skillId] = value };
        }
    }

    public void Replace(IEnumerable<KeyValuePair<int, byte>> skills)
    {
        lock (_writing) _skills = new Dictionary<int, byte>(skills);
    }

    /// <summary>Several skills at once: nobody sees half of them.</summary>
    public void Merge(IEnumerable<KeyValuePair<int, byte>> skills)
    {
        lock (_writing)
        {
            var merged = new Dictionary<int, byte>(_skills);
            foreach (var (skillId, level) in skills) merged[skillId] = level;
            _skills = merged;
        }
    }

    public void Clear() => Replace(Enumerable.Empty<KeyValuePair<int, byte>>());

    public int Count => _skills.Count;
    public IEnumerable<int> Keys => _skills.Keys;
    public IEnumerable<byte> Values => _skills.Values;
    public bool ContainsKey(int skillId) => _skills.ContainsKey(skillId);
    public bool TryGetValue(int skillId, out byte level) => _skills.TryGetValue(skillId, out level);
    public IEnumerator<KeyValuePair<int, byte>> GetEnumerator() => _skills.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
