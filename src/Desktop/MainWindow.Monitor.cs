using System.Globalization;
using System.Text;
using System.Windows.Controls;
using McSimulator;

namespace McSimulator.Desktop;

public partial class MainWindow
{
    private void MonitorFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MemoryGrid is not null)
        {
            RefreshMemoryRows();
        }
    }

    private void RefreshMemoryRows()
    {
        var format = MonitorFormatBox.SelectedIndex;
        uint limit = ExtendedAddresses ? uint.MaxValue : 0xffffff;
        foreach (var row in rows)
        {
            var address = Device.Parse(row.Address);
            if (address.IsBit || format < 2)
            {
                var raw = memory.Get(row.Address);
                row.Value = raw;
                row.Decoded = address.IsBit ? (raw == 0 ? "OFF" : "ON") :
                    (format == 1 ? unchecked((short)raw) : (int)raw).ToString(CultureInfo.InvariantCulture);
                continue;
            }

            var remaining = address.Index <= limit ? (ulong)limit - address.Index + 1 : 0;
            var count = format == 5 ? (int)Math.Min(remaining, 8UL) : 2;
            if (remaining < (ulong)count || count == 0)
            {
                row.Value = memory.Get(row.Address);
                row.Decoded = "주소 범위 초과";
                continue;
            }

            var words = memory.Read(address, count);
            row.Value = words[0];
            row.Decoded = format == 5 ? DisplayAscii(words) : FormatDoubleWord(words, format);
        }
    }

    private static string FormatDoubleWord(ushort[] words, int format)
    {
        var wide = (uint)words[0] | ((uint)words[1] << 16);
        return format switch
        {
            2 => wide.ToString(CultureInfo.InvariantCulture),
            3 => unchecked((int)wide).ToString(CultureInfo.InvariantCulture),
            _ => BitConverter.Int32BitsToSingle(unchecked((int)wide)).ToString("G9", CultureInfo.InvariantCulture)
        };
    }

    private static string DisplayAscii(ushort[] words)
    {
        var builder = new StringBuilder(words.Length * 2);
        foreach (var word in words)
        {
            int low = word & 0xff, high = word >> 8;
            if (low == 0)
            {
                break;
            }

            builder.Append(low is >= 32 and <= 126 ? (char)low : '?');
            if (high == 0)
            {
                break;
            }

            builder.Append(high is >= 32 and <= 126 ? (char)high : '?');
        }

        return builder.Length == 0 ? "(빈 문자열)" : builder.ToString();
    }
}
