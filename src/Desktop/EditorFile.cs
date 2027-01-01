using System.IO;
using System.Text;
using McSimulator.Scenarios;

namespace McSimulator.Desktop;

internal static class EditorFile
{
    public static void Write(string path, string text, bool report)
    {
        if (!Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase))
            throw new FormatException("파일 확장자는 .json을 사용하세요.");
        var bytes = new UTF8Encoding(false,true).GetBytes(text);
        if (!report && bytes.Length is < 1 or > Scenario.MaxBytes)
            throw new FormatException("시나리오 크기는 1~262144바이트여야 합니다.");
        string stage = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        bool staged = false;
        try
        {
            using (var output = new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                staged = true;
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(stage,path,overwrite:true);
            staged = false;
        }
        finally
        {
            if (staged) File.Delete(stage);
        }
    }
}
