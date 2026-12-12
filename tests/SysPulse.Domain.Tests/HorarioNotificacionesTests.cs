namespace SysPulse.Domain.Tests;

public class HorarioNotificacionesTests
{
    // Horas en UTC; Colombia = UTC-5. 2026-12-14 es lunes.
    [Theory]
    [InlineData("2026-12-14T14:00:00Z", true)]  // lunes 9:00
    [InlineData("2026-12-14T13:59:59Z", false)] // lunes 8:59:59
    [InlineData("2026-12-14T20:59:59Z", true)]  // lunes 15:59:59
    [InlineData("2026-12-14T21:00:00Z", false)] // lunes 16:00
    [InlineData("2026-12-18T17:00:00Z", true)]  // viernes 12:00
    [InlineData("2026-12-19T15:00:00Z", false)] // sábado 10:00
    [InlineData("2026-12-20T15:00:00Z", false)] // domingo 10:00
    [InlineData("2026-12-15T03:00:00Z", false)] // lunes 22:00 en Colombia (martes en UTC)
    [InlineData("2026-12-19T01:00:00Z", false)] // viernes 20:00 en Colombia (sábado en UTC)
    public void SoloLunesAViernesDe9a16(string utc, bool permitido) =>
        Assert.Equal(permitido, HorarioNotificaciones.Permitido(DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal)));
}
