namespace VideoDownloader.Native;

public static class DownloadFormat
{
    public static string Bytes(long bytes)
    {
        if (bytes >= 1L<<40) return $"{bytes/(double)(1L<<40):N2} TB";
        if (bytes >= 1L<<30) return $"{bytes/(double)(1L<<30):N2} GB";
        if (bytes >= 1L<<20) return $"{bytes/(double)(1L<<20):N1} MB";
        if (bytes >= 1L<<10) return $"{bytes/(double)(1L<<10):N0} KB";
        return $"{bytes} B";
    }
    public static string Speed(double bytes)
    {
        if (bytes <= 0) return "0 KB/s";
        if (bytes >= 1L<<30) return $"{bytes/(1L<<30):0.#} GB/s";
        if (bytes >= 1L<<20) return $"{bytes/(1L<<20):0.#} MB/s";
        return $"{bytes/1024:0.#} KB/s";
    }
    internal static string TransferSpeed(double bytes)
    {
        if (bytes >= 1L<<30) return FormattableString.Invariant($"{bytes/(1L<<30):0.##} GiB/s");
        if (bytes >= 1L<<20) return FormattableString.Invariant($"{bytes/(1L<<20):0.##} MiB/s");
        if (bytes >= 1L<<10) return FormattableString.Invariant($"{bytes/(1L<<10):0.##} KiB/s");
        return FormattableString.Invariant($"{bytes:0.##} B/s");
    }
    public static string Tray(int ok,int left,int errors,double speed,bool running,bool paused)
    {
        string s=ErrorMessages.Text($"VD | Готово {ok} Осталось {left} Ошибок {errors}",$"VD | OK {ok} Left {left} Err {errors}");
        s+=running ? paused ? ErrorMessages.Text(" | Пауза"," | Paused") : $" | {LocalizeDisplay(Speed(speed))}" : ErrorMessages.Text(" | Завершено"," | Finished");
        return s.Length <= 63 ? s : s[..63];
    }

    internal static string LocalizeDisplay(string value)
    {
        if(!ErrorMessages.IsRussian)return value;
        return value switch
        {
            "Best"=>"Лучшее",
            "Auto"=>"Авто",
            "Unlimited"=>"Без ограничений",
            _=>value.Replace("TiB","ТиБ",StringComparison.Ordinal).Replace("GiB","ГиБ",StringComparison.Ordinal)
                .Replace("MiB","МиБ",StringComparison.Ordinal).Replace("KiB","КиБ",StringComparison.Ordinal)
                .Replace(" TB"," ТБ",StringComparison.Ordinal)
                .Replace(" GB"," ГБ",StringComparison.Ordinal).Replace(" MB"," МБ",StringComparison.Ordinal)
                .Replace(" KB"," КБ",StringComparison.Ordinal).Replace(" B"," Б",StringComparison.Ordinal)
                .Replace("/s","/с",StringComparison.Ordinal)
        };
    }
}
