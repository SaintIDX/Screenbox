using System.Drawing;

namespace ScreenBox.Models;

public class CaptureEntry
{
    public Bitmap Image { get; }
    public DateTime Timestamp { get; }
    public long Bytes { get; }
    public string Label { get; set; } = "";   // optional user-defined name (F2)

    public CaptureEntry(Bitmap image, DateTime timestamp)
    {
        Image = image;
        Timestamp = timestamp;
        Bytes = EstimateBytes(image);
    }

    private static long EstimateBytes(Bitmap bmp) =>
        (long)bmp.Width * bmp.Height * 4;
}

public class CaptureBuffer
{
    private readonly List<CaptureEntry> _items = new();

    public int Count => _items.Count;
    public double TotalMb => _items.Sum(e => e.Bytes) / 1_048_576.0;

    public CaptureEntry? Current => _index >= 0 && _index < _items.Count ? _items[_index] : null;
    public int CurrentIndex => _index + 1;

    private int _index = -1;

    public void Add(CaptureEntry entry)
    {
        // Remove entries after current position when navigating back then capturing
        if (_index >= 0 && _index < _items.Count - 1)
            _items.RemoveRange(_index + 1, _items.Count - _index - 1);

        _items.Add(entry);
        _index = _items.Count - 1;
    }

    public void RemoveFirst()
    {
        if (_items.Count == 0) return;
        _items[0].Image.Dispose();
        _items.RemoveAt(0);
        _index = Math.Max(0, _index - 1);
        if (_items.Count == 0) _index = -1;
    }

    public void Remove(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        _items[index].Image.Dispose();
        _items.RemoveAt(index);
        _index = Math.Clamp(_index, -1, _items.Count - 1);
        if (_items.Count == 0) _index = -1;
    }

    public bool GoNext()
    {
        if (_index >= _items.Count - 1) return false;
        _index++;
        return true;
    }

    public bool GoPrev()
    {
        if (_index <= 0) return false;
        _index--;
        return true;
    }

    public void Clear()
    {
        foreach (var e in _items) e.Image.Dispose();
        _items.Clear();
        _index = -1;
    }

    public async Task ClearAsync()
    {
        var toDispose = _items.ToList();
        _items.Clear();
        _index = -1;
        await Task.Run(() => { foreach (var e in toDispose) e.Image.Dispose(); });
    }

    public IReadOnlyList<CaptureEntry> Items => _items;
}
