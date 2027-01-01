using System.Globalization;
using System.Net;
using McSimulator;

namespace McSimulator.Desktop;

internal static class OperatorInput
{
    private const int MaximumCsvRows = 1024;

    public static ServerOptions Connection(
        bool lan, string addressText, string peerText, string portText, bool tcp, bool udp,
        bool allowWrites, bool iqR, DeviceMemory memory)
    {
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            throw new FormatException("포트는 1에서 65535 사이의 정수로 입력하세요.");
        }

        if (!tcp && !udp)
        {
            throw new FormatException("TCP 또는 UDP를 선택하세요.");
        }

        if (!lan)
        {
            return new ServerOptions("127.0.0.1", port, tcp, udp, tcp && allowWrites, null, iqR, memory);
        }

        var address = PrivateAddress(addressText, "바인딩 IP");
        var peer = PrivateAddress(peerText, "허용 상대 IP");
        if (address.Equals(peer))
        {
            throw new FormatException("바인딩 IP와 허용 상대 IP는 서로 달라야 합니다.");
        }

        return new ServerOptions(address.ToString(), port, true, false, allowWrites, peer.ToString(), iqR, memory);
    }

    private static IPAddress PrivateAddress(string text, string label)
    {
        var input = text.Trim();
        if (!IPAddress.TryParse(input, out var address) || address.ToString() != input)
        {
            throw new FormatException($"{label}에 점으로 구분한 사설 IPv4 주소를 입력하세요.");
        }

        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4 ||
            !(bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
              (bytes[0] == 192 && bytes[1] == 168)))
        {
            throw new FormatException($"{label}에 10.x.x.x, 172.16.x.x부터 172.31.x.x 또는 192.168.x.x 범위의 주소를 입력하세요.");
        }

        return address;
    }

    public static string Address(string text, DeviceMemory memory)
    {
        var input = text.Trim().ToUpperInvariant();
        if (input.Length < 2)
        {
            throw new FormatException("D100 또는 X1A처럼 디바이스 주소를 입력하세요.");
        }

        var prefix = input.StartsWith("ZR", StringComparison.Ordinal) ? "ZR" : input[..1];
        var radix = prefix is "W" or "X" or "Y" or "B" ? NumberStyles.AllowHexSpecifier : NumberStyles.None;
        if (!uint.TryParse(input.AsSpan(prefix.Length), radix, CultureInfo.InvariantCulture, out var number))
        {
            throw new FormatException("디바이스 주소의 숫자와 진법을 확인하세요.");
        }

        var canonical = prefix + number.ToString(radix == NumberStyles.None ? "D" : "X", CultureInfo.InvariantCulture);
        _ = memory.Get(canonical);
        return canonical;
    }

    public static bool IsBit(string address) => address[0] is 'M' or 'L' or 'X' or 'Y' or 'B';

    public static ushort Value(string text, string address)
    {
        var input = text.Trim();
        var hex = input.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!ushort.TryParse(hex ? input.AsSpan(2) : input.AsSpan(),
                hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            throw new FormatException("값은 0에서 65535 사이의 정수 또는 0x로 시작하는 16진수로 입력하세요.");
        }

        if (IsBit(address) && value > 1)
        {
            throw new FormatException("비트 디바이스에는 0 또는 1을 입력하세요.");
        }

        return value;
    }

    public static Dictionary<string, ushort> ParseCsv(string[] lines)
    {
        if (lines.Length == 0 || !lines[0].Trim().Equals("Address,Value", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("CSV 첫 행은 Address,Value여야 합니다.");
        }

        var validationMemory = new DeviceMemory();
        var rows = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (var index = 1; index < lines.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                continue;
            }

            try
            {
                var fields = lines[index].Split(',');
                if (fields.Length != 2)
                {
                    throw new FormatException("주소와 값 두 열이 필요합니다.");
                }

                var address = Address(fields[0], validationMemory);
                var value = Value(fields[1], address);
                validationMemory.Set(address, value);
                if (!rows.TryAdd(address, value))
                {
                    throw new FormatException($"디바이스 주소가 중복됩니다. {address}");
                }

                if (rows.Count > MaximumCsvRows)
                {
                    throw new FormatException($"한 번에 최대 {MaximumCsvRows}개 디바이스를 불러올 수 있습니다.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                throw new FormatException($"CSV {index + 1}행 오류. {ex.Message}", ex);
            }
        }

        return rows;
    }
}
