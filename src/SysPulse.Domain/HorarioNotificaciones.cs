namespace SysPulse.Domain;

/// <summary>
/// Horario de notificaciones externas (Telegram y correo), decisión del dueño (12-dic-2026): solo de lunes a
/// viernes, de 9:00 a 16:00 (hora de Colombia, UTC-5 todo el año). Fuera de ese horario no se envía ninguna:
/// el aviso se descarta (no se acumula para después). Los incidentes y eventos siguen registrándose en la
/// plataforma. Los códigos que la propia persona pide (verificación, recuperación) no son notificaciones.
/// </summary>
public static class HorarioNotificaciones
{
    /// <summary>Colombia no tiene horario de verano: el desfase es fijo y no depende de la zona del servidor.</summary>
    private static readonly TimeSpan DesfaseColombia = TimeSpan.FromHours(-5);

    public static readonly TimeSpan Inicio = TimeSpan.FromHours(9);
    public static readonly TimeSpan Fin = TimeSpan.FromHours(16);

    /// <summary>True de lunes a viernes entre las 9:00 (incluida) y las 16:00 (excluida), hora de Colombia.</summary>
    public static bool Permitido(DateTime utc)
    {
        var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc) + DesfaseColombia;
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        return local.TimeOfDay >= Inicio && local.TimeOfDay < Fin;
    }
}
