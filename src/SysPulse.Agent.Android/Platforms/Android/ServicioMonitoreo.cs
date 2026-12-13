using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using global::Android.Runtime;
using Microsoft.Extensions.Logging;
using SysPulse.Agent.Android.Collectors;
using SysPulse.Agent.Core;
using SysPulse.Agent.Core.Buffer;
using SysPulse.Agent.Core.Collectors;
using SysPulse.Agent.Core.Envio;
using SysPulse.Domain;

namespace SysPulse.Agent.Android;

/// <summary>
/// Servicio en primer plano de tipo specialUse (sección 5): corre el motor común 24/7 con los colectores de Android.
/// Se declara a mano en AndroidManifest.xml (incluye la propiedad PROPERTY_SPECIAL_USE_FGS_SUBTYPE).
/// </summary>
[Register("dev.syspulse.agent.ServicioMonitoreo")]
public sealed partial class ServicioMonitoreo : Service
{
    public const string AccionDetener = "dev.syspulse.agent.DETENER";
    private const string Canal = "syspulse_monitoreo";
    private const string CanalSilencioso = "syspulse_monitoreo_silencioso";
    /// <summary>Si la notificación del servicio está en el canal normal (dentro del horario de avisos).</summary>
    private bool _enHorario = true;
    private const int IdNotificacion = 1001;

    private static readonly ILoggerFactory Logs = Logcat.CrearFactory();

    private CancellationTokenSource? _cancelacion;
    private PowerManager.WakeLock? _wakeLock;
    private BufferLocal? _buffer;

    /// <summary>Motor en ejecución (la pantalla lee su estado). Null si el servicio no corre.</summary>
    public static MotorAgente? Motor { get; private set; }

    private static DateTimeOffset _inicioMotor = DateTimeOffset.MaxValue;

    /// <summary>
    /// El servicio corre pero el motor dejó de medir (colgado o fallando sin parar) por más de
    /// <see cref="VigilanteReceiver.SinLatido"/>: el vigilante reinicia la app.
    /// </summary>
    public static bool Detenido
    {
        get
        {
            var ahora = DateTimeOffset.UtcNow;
            if (ahora - _inicioMotor < VigilanteReceiver.SinLatido) return false;
            var ultimo = Motor?.Estado.UltimoCiclo;
            return Motor is not null && (ultimo is null || ahora - ultimo > VigilanteReceiver.SinLatido);
        }
    }

    public static void Iniciar(Context contexto)
    {
        var intento = new Intent(contexto, typeof(ServicioMonitoreo));
        contexto.StartForegroundService(intento);
    }

    private const string CanalAviso = "syspulse_monitoreo_detenido";
    private const int IdAviso = 1003;
    private static ServicioMonitoreo? _instancia;

    /// <summary>
    /// Inicio desde segundo plano (vigilante, arranque). Si Android no lo permite (la app no tiene "Sin restricciones"
    /// de batería), queda una notificación para reanudar el monitoreo con un toque; el vigilante vuelve a intentar.
    /// </summary>
    public static void IniciarSeguro(Context contexto)
    {
        try
        {
            Iniciar(contexto);
            (contexto.GetSystemService(NotificationService) as NotificationManager)?.Cancel(IdAviso);
        }
        catch (Java.Lang.Exception)
        {
            AvisarDetenido(contexto);
        }
        catch (InvalidOperationException)
        {
            AvisarDetenido(contexto);
        }
    }

    private static void AvisarDetenido(Context contexto)
    {
        // Horario de notificaciones: fuera de L-V 9-16 (Colombia) no se avisa; el vigilante reintenta y, si el
        // monitoreo sigue detenido, el aviso llega dentro del horario.
        if (!HorarioNotificaciones.Permitido(DateTime.UtcNow)) return;
        if (contexto.GetSystemService(NotificationService) is not NotificationManager gestor) return;
        using (var canal = new NotificationChannel(CanalAviso, "Monitoreo detenido", NotificationImportance.High)
        {
            Description = "Aviso cuando el sistema cerró el monitoreo de SysPulse",
        })
        {
            gestor.CreateNotificationChannel(canal);
        }
        var abrir = PendingIntent.GetActivity(contexto, IdAviso, new Intent(contexto, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        gestor.Notify(IdAviso, new Notification.Builder(contexto, CanalAviso)
            .SetContentTitle("SysPulse se detuvo")
            .SetContentText("El sistema cerró el monitoreo. Toca para reanudarlo.")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetContentIntent(abrir)
            .SetAutoCancel(true)
            .Build());
    }

    /// <summary>El motor dejó de medir sin caerse (colgado): se cancela y arranca uno nuevo en el mismo servicio.</summary>
    public static void ReiniciarMotor()
    {
        if (_instancia is not { } s) return;
        s._cancelacion?.Cancel();
        s._cancelacion?.Dispose();
        s._cancelacion = new CancellationTokenSource();
        var token = s._cancelacion.Token;
        _ = Task.Run(() => s.CorrerAsync(token));
    }

    public static void Detener(Context contexto)
    {
        VigilanteReceiver.Cancelar(contexto);
        var intento = new Intent(contexto, typeof(ServicioMonitoreo)).SetAction(AccionDetener);
        contexto.StartService(intento);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == AccionDetener)
        {
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        CrearCanal();
        _enHorario = HorarioNotificaciones.Permitido(DateTime.UtcNow);
        var notificacion = NotificacionMonitoreo(_enHorario);

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            StartForeground(IdNotificacion, notificacion, ForegroundService.TypeSpecialUse);
        }
        else
        {
            StartForeground(IdNotificacion, notificacion);
        }

        // Vigilante: aunque el sistema cierre la app, una alarma la vuelve a abrir.
        _instancia = this;
        VigilanteReceiver.Programar(this);
        (GetSystemService(NotificationService) as NotificationManager)?.Cancel(IdAviso);

        if (_cancelacion is null)
        {
            _cancelacion = new CancellationTokenSource();
            // Wake lock parcial: el teléfono está siempre cargando, así que el costo de batería no importa,
            // y evita que la CPU se duerma entre lecturas.
            if (GetSystemService(PowerService) is PowerManager energia)
            {
                _wakeLock = energia.NewWakeLock(WakeLockFlags.Partial, "SysPulse::Monitoreo");
                _wakeLock?.Acquire();
            }
            _ = Task.Run(() => CorrerAsync(_cancelacion.Token));
            _ = Task.Run(() => VigilarHorarioAsync(_cancelacion.Token));
        }

        return StartCommandResult.Sticky;
    }

    /// <summary>
    /// Corre el motor y, si se detiene por un error, lo vuelve a arrancar con una espera creciente (30 s a 5 min).
    /// Antes quedaba detenido con la notificación visible y el equipo dejaba de reportar.
    /// </summary>
    private async Task CorrerAsync(CancellationToken ct)
    {
        var log = Logs.CreateLogger<ServicioMonitoreo>();
        var espera = TimeSpan.FromSeconds(30);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var opciones = await ConfiguracionAndroid.CargarOpcionesAsync();
                _buffer ??= new BufferLocal(Path.Combine(opciones.CarpetaDatos, "agente.db"));
                ICollector[] colectores = [new BateriaCollector(), new SistemaCollector(), new RedMovilCollector()];
                _inicioMotor = DateTimeOffset.UtcNow;
                Motor = new MotorAgente(colectores, opciones, _buffer, Logs.CreateLogger<MotorAgente>());
                // Versión nueva publicada en la configuración central: se descarga y se avisa con una notificación.
                Motor.ConfiguracionAplicada += config => ActualizadorAndroid.Revisar(this, config, log);
                await Motor.EjecutarAsync(AppInfo.Current.VersionString, [], ct);
                espera = TimeSpan.FromSeconds(30);
            }
            catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // Detenido por el usuario.
            }
#pragma warning disable CA1031 // El servicio no debe caerse: se registra y el motor vuelve a arrancar.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogMotorDetenido(log, ex);
            }

            try
            {
                await Task.Delay(espera, ct);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            espera = TimeSpan.FromTicks(Math.Min(espera.Ticks * 2, TimeSpan.FromMinutes(5).Ticks));
        }
    }

    /// <summary>
    /// Horario de notificaciones (todos los dispositivos): cada minuto revisa si se entró o salió de L-V 9-16
    /// (Colombia). Android exige una notificación mientras corre un servicio en primer plano (sin ella el monitoreo se
    /// detiene), así que fuera del horario pasa al canal de prioridad mínima: sin ícono, sin sonido y plegada al fondo.
    /// La actualización obligatoria se publica o retira con el mismo horario.
    /// </summary>
    private async Task VigilarHorarioAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            var permitido = HorarioNotificaciones.Permitido(DateTime.UtcNow);
            ActualizadorAndroid.AplicarHorario(this, permitido);
            if (permitido == _enHorario) continue;
            _enHorario = permitido;
            (GetSystemService(NotificationService) as NotificationManager)?.Notify(IdNotificacion, NotificacionMonitoreo(permitido));
        }
    }

    private Notification NotificacionMonitoreo(bool enHorario) =>
        new Notification.Builder(this, enHorario ? Canal : CanalSilencioso)
            .SetContentTitle("SysPulse monitoreando")
            .SetContentText(enHorario ? "Batería, temperatura, memoria y red cada minuto" : "Fuera del horario de avisos (L-V 9-16): sigue midiendo en silencio")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetOngoing(true)
            .SetContentIntent(PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable))
            .Build();

    /// <summary>La app se quitó de Recientes: algunos fabricantes cierran también el servicio, así que se programa su regreso.</summary>
    public override void OnTaskRemoved(Intent? rootIntent)
    {
        if (ConfiguracionAndroid.MonitoreoActivo) VigilanteReceiver.Programar(this, TimeSpan.FromSeconds(5));
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        if (ReferenceEquals(_instancia, this)) _instancia = null;
        _cancelacion?.Cancel();
        _cancelacion?.Dispose();
        _cancelacion = null;
        if (_wakeLock?.IsHeld == true) _wakeLock.Release();
        _wakeLock = null;
        Motor = null;
        _buffer?.Dispose();
        base.OnDestroy();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "El motor se detuvo por un error; se reintenta")]
    private static partial void LogMotorDetenido(ILogger logger, Exception ex);

    private void CrearCanal()
    {
        if (GetSystemService(NotificationService) is not NotificationManager gestor) return;
        using var canal = new NotificationChannel(Canal, "Monitoreo de SysPulse", NotificationImportance.Low)
        {
            Description = "Aviso permanente mientras SysPulse mide el teléfono",
        };
        gestor.CreateNotificationChannel(canal);
        using var silencioso = new NotificationChannel(CanalSilencioso, "Monitoreo fuera de horario", NotificationImportance.Min)
        {
            Description = "Aviso mínimo (sin ícono ni sonido) fuera del horario de avisos L-V 9-16",
        };
        gestor.CreateNotificationChannel(silencioso);
    }
}
