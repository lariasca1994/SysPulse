using System.Globalization;

namespace SysPulse.Infrastructure.Telegram;

/// <summary>
/// Formato de los mensajes del bot (HTML de Telegram: negrita, cursiva y código). Todos los mensajes llevan la
/// misma marca arriba; los datos que vienen de personas o equipos se escapan siempre con <see cref="Esc"/>.
/// </summary>
public static class FormatoTelegram
{
    public const string Marca = "📡 <b>Monitoreo e incidentes TI</b>";

    private static readonly TimeZoneInfo Zona = BuscarZona();
    private static readonly string[] Meses = ["ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic"];

    /// <summary>Escapa los tres caracteres que Telegram interpreta en HTML.</summary>
    public static string Esc(string? texto) =>
        (texto ?? "").Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>Mensaje simple: marca, título con ícono y un cuerpo ya en HTML (escapado por quien lo arma).</summary>
    public static string Mensaje(string icono, string titulo, string? cuerpoHtml = null) =>
        cuerpoHtml is null
            ? $"{Marca}\n\n{icono} <b>{Esc(titulo)}</b>"
            : $"{Marca}\n\n{icono} <b>{Esc(titulo)}</b>\n{cuerpoHtml}";

    /// <summary>Aviso con datos: marca, título, filas «etiqueta: valor» y la hora de Colombia al pie.</summary>
    public static string Aviso(string titulo, IEnumerable<(string Etiqueta, string Valor)> filas, DateTime? utc = null)
    {
        var lineas = filas.Where(f => !string.IsNullOrWhiteSpace(f.Valor)).Select(f => $"▸ <b>{Esc(f.Etiqueta)}:</b> {Esc(f.Valor)}");
        return $"{Marca}\n\n<b>{Esc(titulo)}</b>\n\n{string.Join("\n", lineas)}\n\n<i>{Fecha(utc ?? DateTime.UtcNow)} · hora de Colombia</i>";
    }

    /// <summary>Fecha corta en hora de Colombia, por ejemplo «18 dic 2026, 3:05 p. m.».</summary>
    public static string Fecha(DateTime utc)
    {
        var l = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zona);
        var hora = l.ToString("h:mm", CultureInfo.InvariantCulture);
        return $"{l.Day} {Meses[l.Month - 1]} {l.Year}, {hora} {(l.Hour < 12 ? "a. m." : "p. m.")}";
    }

    private static TimeZoneInfo BuscarZona()
    {
        foreach (var id in new[] { "America/Bogota", "SA Pacific Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Colombia", TimeSpan.FromHours(-5), "Colombia", "Colombia");
    }
}
