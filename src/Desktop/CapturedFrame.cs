using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using McSimulator;

namespace McSimulator.Desktop;

internal sealed record CapturedFrame(
    long Sequence, double ElapsedMs, long Connection, string Request, string? Response, string Mode, string Reason)
{
    private static ushort Little16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);

    public FrameRow Describe(bool modbus)
    {
        var request = Prefix(Request);
        var response = Prefix(Response);
        var (kind, command, code) = modbus ? DescribeModbus(request, response) : DescribeMc(request, response);
        return new(this, kind, command, code);
    }

    private (string Kind, string Command, string Code) DescribeModbus(byte[] request, byte[] response)
    {
        if (request.Length < 8)
        {
            return ("Modbus TCP", "MBAP 헤더", "응답 없음");
        }

        int unit = request[6];
        int function = request[7];
        var description = $"FC{function:X2} / Unit {unit}";
        if (request.Length >= 12 && function is >= 1 and <= 4)
        {
            var area = function switch { 1 => "coil", 2 => "discrete", 3 => "holding", _ => "input" };
            var address = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8));
            var count = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(10));
            description += $" / {area}:{address} ({count}점)";
        }

        var code = response.Length < 8 ? "응답 없음" :
            response[7] < 0x80 ? "정상" : response.Length >= 9 ? $"예외 {response[8]:X2}" : "짧은 응답";
        return ("Modbus TCP", description, code);
    }

    private (string Kind, string Command, string Code) DescribeMc(byte[] request, byte[] response)
    {
        var transport = Connection == 0 ? "UDP" : "TCP";
        if (request.Length < 2)
        {
            return ($"MC {transport}", "짧은 요청", "응답 없음");
        }

        bool ascii = request.AsSpan().StartsWith("5000"u8) || request.AsSpan().StartsWith("5400"u8);
        bool four = ascii ? request[1] == (byte)'4' : request[0] == 0x54;
        if (!ascii && (request[0] is not (0x50 or 0x54) || request[1] != 0))
        {
            return ($"MC {transport}", "헤더 확인", "응답 없음");
        }

        string kind = $"MC {(four ? "4E" : "3E")} {transport}" + (ascii ? " ASCII" : " Binary");
        int extra = four ? 4 : 0;
        string code = response.Length == 0 ? "응답 없음" : "짧은 응답";
        if (ascii)
        {
            int start = 22 + extra * 2;
            int responseCode = 18 + extra * 2;
            if (response.Length >= responseCode + 4)
            {
                code = Encoding.ASCII.GetString(response, responseCode, 4);
            }

            if (request.Length < start + 8)
            {
                return (kind, "짧은 요청", code);
            }

            string text = Encoding.ASCII.GetString(request);
            string command = text.Substring(start, 4);
            string sub = text.Substring(start + 4, 4);
            return (kind, McLabel(command, sub, AsciiAddress(text[(start + 8)..], command, sub)), code);
        }

        if (response.Length >= 11 + extra)
        {
            code = $"{Little16(response.AsSpan(9 + extra)):X4}";
        }

        if (request.Length < 15 + extra)
        {
            return (kind, "짧은 요청", code);
        }

        var cmd = Little16(request.AsSpan(11 + extra));
        var subCommand = Little16(request.AsSpan(13 + extra));
        return (kind, McLabel($"{cmd:X4}", $"{subCommand:X4}",
            BinaryAddress(request.AsSpan(15 + extra), cmd, subCommand)), code);
    }

    private static string McLabel(string command, string sub, string address)
    {
        var label = command switch
        {
            "0101" => "CPU 모델",
            "0401" when sub is "0080" or "0082" => "모듈 버퍼 읽기",
            "0401" => "일괄 읽기",
            "1401" => "일괄 쓰기",
            "0601" => "메모리 읽기",
            _ => "명령"
        };
        return address.Length == 0 ? $"{label} {command}/{sub}" : $"{label} {command}/{sub} / {address}";
    }

    private static string BinaryAddress(ReadOnlySpan<byte> data, ushort command, ushort sub)
    {
        if (command != 0x0401 && command != 0x1401)
        {
            return "";
        }

        if (sub is 0x80 or 0x82)
        {
            int headSize = sub == 0x80 ? 3 : 4;
            int moduleOffset = headSize == 3 ? 8 : 10;
            if (data.Length < moduleOffset + 5)
            {
                return "";
            }

            uint head = headSize == 3 ? U24(data[2..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[2..]);
            int count = Little16(data[(moduleOffset + 3)..]);
            int module = Little16(data[moduleOffset..]);
            return $@"U{module:X}\G{head} ({count}점)";
        }

        var extended = sub is 2 or 3;
        int size = extended ? 6 : 4;
        if (sub > 3 || data.Length < size + 2)
        {
            return "";
        }

        uint index = extended ? BinaryPrimitives.ReadUInt32LittleEndian(data) : U24(data);
        int code = extended ? Little16(data[4..]) : data[3];
        int quantity = Little16(data[size..]);
        if (code <= byte.MaxValue && new Device((byte)code, index) is { Valid: true } device)
        {
            return $"{device} ({quantity}점)";
        }

        return $"코드 {code:X2} / 주소 {index} ({quantity}점)";
    }

    private static uint U24(ReadOnlySpan<byte> span) => (uint)(span[0] | span[1] << 8 | span[2] << 16);

    private static string AsciiAddress(string data, string command, string sub)
    {
        if (command=="0401" && sub is "0080" or "0082" && data.StartsWith("00U",StringComparison.Ordinal))
        {
            int start = sub=="0080" ? 11 : 14;
            int width = sub=="0080" ? 6 : 8;
            if (data.Length==(sub=="0080" ? 24 : 30) &&
                int.TryParse(data.AsSpan(3,3),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int unit) &&
                uint.TryParse(data.AsSpan(start,width),NumberStyles.None,CultureInfo.InvariantCulture,out uint head) &&
                int.TryParse(data.AsSpan(data.Length-4),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int points))
                return $@"U{unit:X}\G{head} ({points}점)";
        }
        if (command is not ("0401" or "1401") || sub is not ("0000" or "0001" or "0002" or "0003"))
        {
            return "";
        }

        int prefix = sub is "0002" or "0003" ? 4 : 2;
        int digits = prefix == 4 ? 8 : 6;
        if (data.Length < prefix + digits + 4 ||
            !int.TryParse(data.AsSpan(prefix + digits, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var count))
        {
            return "";
        }

        string name = data[..prefix].TrimEnd('*',' ');
        if (name=="ZR" && uint.TryParse(data.AsSpan(prefix,digits),NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,out var zr)) return $"ZR{zr} ({count}점)";
        string number = data.Substring(prefix, digits).TrimStart('0');
        return $"{name}{(number.Length == 0 ? "0" : number)} ({count}점)";
    }

    private static byte[] Prefix(string? hex) => string.IsNullOrEmpty(hex) ? [] :
        Convert.FromHexString(hex.AsSpan(0, Math.Min(hex.Length, 160)));
}

internal sealed record FrameRow(CapturedFrame Frame, string Kind, string Command, string Code)
{
    public long Sequence => Frame.Sequence;
    public double ElapsedMs => Frame.ElapsedMs;
}
