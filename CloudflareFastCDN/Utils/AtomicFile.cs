using System.Text;

namespace CloudflareFastCDN.Utils
{
    /// <summary>
    /// 原子写入本地状态文件（先写同目录临时文件再覆盖替换），避免强杀或断电时损坏 JSON。
    /// </summary>
    internal static class AtomicFile
    {
        public static void WriteAllText(string path, string content)
        {
            WriteAllBytes(path, Encoding.UTF8.GetBytes(content));
        }

        public static void WriteAllBytes(string path, byte[] bytes)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{path}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // ignore cleanup failures
                }

                throw;
            }
        }
    }
}
