using Microsoft.AspNetCore.Identity;
using MongoDB.Bson;
using MongoDB.Driver;
using SysPulse.Domain;
using SysPulse.Infrastructure.Correo;
using SysPulse.Infrastructure.Persistencia;
using SysPulse.Infrastructure.Seguridad;
using SysPulse.Infrastructure.Telegram;

namespace SysPulse.Infrastructure.Cuentas;

public sealed record SolicitudRegistro(string? Nombre, string? Email, string? Password, string? Nivel, string? Telegram, string? Pais);

public sealed record ResultadoRegistro(string UsuarioId, string EnlaceTelegram, string TelegramMostrado, string? EnlaceCorreoDesarrollo);

public enum PasoLogin { CredencialesInvalidas, Bloqueado, Inactivo, FaltaCorreo, FaltaTelegram, CambiarPassword, ConfigurarMfa, Mfa }

public sealed record ResultadoLogin(PasoLogin Paso, UsuarioDoc? Usuario, DateTime? BloqueadoHasta = null);

public sealed record ConfiguracionMfa(string Secreto, string UriQr);

/// <summary>Métodos activos del segundo factor y el que se pide por defecto ("app" o "correo").</summary>
public sealed record EstadoMfa(bool App, bool Correo, string? Preferido)
{
    public bool Configurado => App || Correo;
}

public enum ResultadoCodigo { Correcto, Incorrecto, Vencido, Bloqueado }

/// <summary>
/// Cuentas de usuario (sección 12): registro propio con nivel N1/N2/N3, verificación de correo y de Telegram,
/// contraseña con hash PBKDF2, bloqueo por intentos, MFA TOTP con códigos de recuperación, y admin semilla.
/// </summary>
public sealed class ServicioCuentas(
    ContextoMongo db,
    Cifrado cifrado,
    ClienteTelegram telegram,
    ServicioCorreo correo,
    Auditoria auditoria,
    OpcionesCuentas opciones)
{
    public const int MaxIntentosLogin = 5;
    public static readonly TimeSpan DuracionBloqueo = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan VigenciaInicioTelegram = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan VigenciaCodigoTelegram = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VigenciaCorreo = TimeSpan.FromHours(24);
    private const int MaxIntentosCodigo = 5;
    private const int MaxCodigosTelegram = 3;

    private readonly PasswordHasher<UsuarioDoc> _hasher = new();

    // ───────────── Registro ─────────────

    public async Task<(ResultadoRegistro? Resultado, Dictionary<string, string> Errores)> RegistrarAsync(SolicitudRegistro s, string? ip, CancellationToken ct)
    {
        var errores = new Dictionary<string, string>(StringComparer.Ordinal);
        void Validar(string campo, string? error)
        {
            if (error is not null) errores[campo] = error;
        }

        Validar("nombre", ReglasRegistro.ValidarNombre(s.Nombre));
        Validar("email", ReglasRegistro.ValidarEmail(s.Email));
        Validar("password", ReglasRegistro.ValidarPassword(s.Password, s.Email));
        Validar("nivel", ReglasRegistro.ValidarNivel(s.Nivel));
        var (contacto, errorTelegram) = ReglasRegistro.ValidarTelegram(s.Telegram, string.IsNullOrWhiteSpace(s.Pais) ? "CO" : s.Pais!.ToUpperInvariant());
        Validar("telegram", errorTelegram);
        if (errores.Count > 0) return (null, errores);

        var email = s.Email!.Trim().ToLowerInvariant();
        if (await db.Usuarios.Find(u => u.Email == email).AnyAsync(ct).ConfigureAwait(false))
        {
            // Mensaje genérico: no revela si el correo existe con otros datos.
            errores["email"] = "Ya existe una cuenta con ese correo.";
            return (null, errores);
        }

        var usuario = new UsuarioDoc
        {
            Id = ObjectId.GenerateNewId(),
            Nombre = s.Nombre!.Trim(),
            Email = email,
            Rol = s.Nivel!,
            NivelTecnico = s.Nivel!,
            Creado = DateTime.UtcNow,
            Telegram = new TelegramDoc
            {
                Usuario = contacto!.Usuario,
                TelefonoCifrado = contacto.TelefonoE164 is null ? null : cifrado.Cifrar(contacto.TelefonoE164),
                TelefonoMascara = contacto.TelefonoE164 is null ? null : contacto.Mostrar(),
            },
        };
        usuario.PasswordHash = _hasher.HashPassword(usuario, s.Password!);
        await db.Usuarios.InsertOneAsync(usuario, cancellationToken: ct).ConfigureAwait(false);

        var enlaceTelegram = await CrearVerificacionTelegramAsync(usuario.Id, ct).ConfigureAwait(false);
        var enlaceCorreo = await EnviarVerificacionCorreoAsync(usuario, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.registrada", usuario.Id, ip, $"nivel {usuario.Rol}", "usuario", usuario.Id.ToString(), ct).ConfigureAwait(false);

        return (new ResultadoRegistro(usuario.Id.ToString(), enlaceTelegram, contacto.Mostrar(), correo.EnviaDeVerdad ? null : enlaceCorreo), errores);
    }

    // ───────────── Correo ─────────────

    private async Task<string> EnviarVerificacionCorreoAsync(UsuarioDoc usuario, CancellationToken ct)
    {
        var token = Cifrado.TokenAleatorio();
        await db.Verificaciones.InsertOneAsync(new VerificacionDoc
        {
            UsuarioId = usuario.Id,
            Tipo = TipoVerificacion.Correo,
            TokenHash = Cifrado.Hash(token),
            Expira = DateTime.UtcNow + VigenciaCorreo,
            Creado = DateTime.UtcNow,
        }, cancellationToken: ct).ConfigureAwait(false);

        var enlace = $"{opciones.UrlWeb.TrimEnd('/')}/verificar-correo?token={token}";
        var (asunto, html, texto) = PlantillasCorreo.VerificarCorreo(usuario.Nombre, enlace);
        await correo.EnviarAsync(usuario.Email, asunto, html, texto, ct).ConfigureAwait(false);
        return enlace;
    }

    public async Task<bool> VerificarCorreoAsync(string? token, string? ip, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var hash = Cifrado.Hash(token);
        var v = await db.Verificaciones.FindOneAndDeleteAsync(
            x => x.TokenHash == hash && x.Tipo == TipoVerificacion.Correo && x.Expira > DateTime.UtcNow, cancellationToken: ct).ConfigureAwait(false);
        if (v is null) return false;
        await db.Usuarios.UpdateOneAsync(u => u.Id == v.UsuarioId, Builders<UsuarioDoc>.Update.Set(u => u.EmailVerificado, true), cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.correo_verificado", v.UsuarioId, ip, ct: ct).ConfigureAwait(false);
        return true;
    }

    // ───────────── Telegram ─────────────

    private async Task<string> CrearVerificacionTelegramAsync(ObjectId usuarioId, CancellationToken ct)
    {
        await db.Verificaciones.DeleteManyAsync(v => v.UsuarioId == usuarioId && v.Tipo == TipoVerificacion.Telegram, ct).ConfigureAwait(false);
        var token = Cifrado.TokenAleatorio(24);
        await db.Verificaciones.InsertOneAsync(new VerificacionDoc
        {
            UsuarioId = usuarioId,
            Tipo = TipoVerificacion.Telegram,
            TokenHash = Cifrado.Hash(token),
            Expira = DateTime.UtcNow + VigenciaInicioTelegram,
            Creado = DateTime.UtcNow,
        }, cancellationToken: ct).ConfigureAwait(false);
        return $"https://t.me/{opciones.UsuarioBot}?start={token}";
    }

    /// <summary>Nuevo enlace de verificación (vencido, o la persona cambió de cuenta de Telegram).</summary>
    public async Task<string?> NuevoEnlaceTelegramAsync(string usuarioId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(usuarioId, out var id)) return null;
        var usuario = await db.Usuarios.Find(u => u.Id == id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return usuario is null || usuario.Telegram.Verificado ? null : await CrearVerificacionTelegramAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Procesa un mensaje del bot. Un bot no puede escribir primero: la persona pulsa Iniciar desde el enlace
    /// (t.me/bot?start=token). Se confirma la identidad (por @usuario, o compartiendo su propio número) y se envía un código.
    /// </summary>
    public async Task ProcesarTelegramAsync(ActualizacionTelegram actualizacion, CancellationToken ct)
    {
        var mensaje = actualizacion.Mensaje;
        if (mensaje is null || mensaje.Chat.Tipo != "private") return;
        var chatId = mensaje.Chat.Id;

        if (mensaje.Texto?.StartsWith("/start ", StringComparison.Ordinal) == true)
        {
            var hash = Cifrado.Hash(mensaje.Texto["/start ".Length..].Trim());
            var v = await db.Verificaciones.Find(x => x.TokenHash == hash && x.Tipo == TipoVerificacion.Telegram && x.Expira > DateTime.UtcNow)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (v is null)
            {
                await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("⌛", "El enlace no es válido o ya venció", "Pide uno nuevo desde la plataforma."), ct: ct).ConfigureAwait(false);
                return;
            }
            var usuario = await db.Usuarios.Find(u => u.Id == v.UsuarioId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (usuario is null) return;

            await db.Verificaciones.UpdateOneAsync(x => x.Id == v.Id, Builders<VerificacionDoc>.Update.Set(x => x.ChatId, chatId), cancellationToken: ct).ConfigureAwait(false);

            if (usuario.Telegram.Usuario is not null)
            {
                if (!ReglasRegistro.CoincideUsuario(usuario.Telegram.Usuario, mensaje.De?.Usuario))
                {
                    await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("⚠️", "Esta cuenta de Telegram no coincide", $"Registraste <b>@{FormatoTelegram.Esc(usuario.Telegram.Usuario)}</b>. Inicia el bot desde esa cuenta o corrige tu @usuario en la plataforma."), ct: ct).ConfigureAwait(false);
                    return;
                }
                await EnviarCodigoAsync(v.Id, chatId, ct).ConfigureAwait(false);
            }
            else
            {
                await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("📱", "Confirma tu número", "Toca el botón <b>Compartir mi número</b> que aparece abajo."), pedirContacto: true, ct: ct).ConfigureAwait(false);
            }
            return;
        }

        if (mensaje.Contacto is not null)
        {
            var v = await db.Verificaciones.Find(x => x.ChatId == chatId && x.Tipo == TipoVerificacion.Telegram && x.Expira > DateTime.UtcNow)
                .SortByDescending(x => x.Creado).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (v is null) return;
            var usuario = await db.Usuarios.Find(u => u.Id == v.UsuarioId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (usuario?.Telegram.TelefonoCifrado is null) return;

            var esPropio = mensaje.Contacto.UsuarioId is not null && mensaje.Contacto.UsuarioId == mensaje.De?.Id;
            var coincide = ReglasRegistro.CoincideTelefono(cifrado.Descifrar(usuario.Telegram.TelefonoCifrado), mensaje.Contacto.Telefono);
            if (!esPropio || !coincide)
            {
                await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("⚠️", "El número no coincide", "Comparte el número de esta cuenta de Telegram, el mismo que registraste en la plataforma."), quitarTeclado: true, ct: ct).ConfigureAwait(false);
                return;
            }
            await EnviarCodigoAsync(v.Id, chatId, ct).ConfigureAwait(false);
            return;
        }

        await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("👋", "Hola, soy el bot de avisos", "Para vincular tu cuenta, usa el enlace <b>Verificar en Telegram</b> que aparece al registrarte."), ct: ct).ConfigureAwait(false);
    }

    private async Task EnviarCodigoAsync(ObjectId verificacionId, long chatId, CancellationToken ct)
    {
        var v = await db.Verificaciones.Find(x => x.Id == verificacionId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (v is null) return;
        if (v.CodigosEnviados >= MaxCodigosTelegram)
        {
            await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("⛔", "Se alcanzó el máximo de códigos", "Pide un enlace nuevo desde la plataforma."), quitarTeclado: true, ct: ct).ConfigureAwait(false);
            return;
        }
        var codigo = Cifrado.Codigo6();
        await db.Verificaciones.UpdateOneAsync(x => x.Id == verificacionId, Builders<VerificacionDoc>.Update
            .Set(x => x.IdentidadConfirmada, true)
            .Set(x => x.CodigoHash, Cifrado.Hash(codigo))
            .Set(x => x.Intentos, 0)
            .Inc(x => x.CodigosEnviados, 1)
            .Set(x => x.Expira, DateTime.UtcNow + VigenciaCodigoTelegram), cancellationToken: ct).ConfigureAwait(false);
        await telegram.EnviarAsync(chatId, FormatoTelegram.Mensaje("🔑", "Tu código de verificación", $"<code>{FormatoTelegram.Esc(codigo)}</code>\n\n<i>Vence en 10 minutos. No lo compartas con nadie.</i>"), quitarTeclado: true, ct: ct).ConfigureAwait(false);
    }

    public async Task<string?> ConfirmarTelegramAsync(string usuarioId, string? codigo, string? ip, CancellationToken ct)
    {
        if (!ObjectId.TryParse(usuarioId, out var id) || string.IsNullOrWhiteSpace(codigo)) return "Código inválido.";
        var v = await db.Verificaciones.Find(x => x.UsuarioId == id && x.Tipo == TipoVerificacion.Telegram && x.IdentidadConfirmada && x.Expira > DateTime.UtcNow)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (v?.CodigoHash is null || v.ChatId is null) return "Primero abre el enlace en Telegram y sigue las instrucciones del bot.";
        if (v.Intentos >= MaxIntentosCodigo) return "Demasiados intentos. Pide un nuevo enlace.";

        if (!Cifrado.IgualesTiempoConstante(v.CodigoHash, Cifrado.Hash(codigo.Trim())))
        {
            await db.Verificaciones.UpdateOneAsync(x => x.Id == v.Id, Builders<VerificacionDoc>.Update.Inc(x => x.Intentos, 1), cancellationToken: ct).ConfigureAwait(false);
            return "El código no es correcto.";
        }

        if (await db.Usuarios.Find(u => u.Telegram.ChatId == v.ChatId && u.Id != id).AnyAsync(ct).ConfigureAwait(false))
            return "Esa cuenta de Telegram ya está vinculada a otro usuario.";

        await db.Usuarios.UpdateOneAsync(u => u.Id == id, Builders<UsuarioDoc>.Update
            .Set(u => u.Telegram.ChatId, v.ChatId)
            .Set(u => u.Telegram.Verificado, true)
            .Set(u => u.Telegram.VerificadoEn, DateTime.UtcNow), cancellationToken: ct).ConfigureAwait(false);
        await db.Verificaciones.DeleteOneAsync(x => x.Id == v.Id, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.telegram_verificado", id, ip, ct: ct).ConfigureAwait(false);
        await telegram.EnviarAsync(v.ChatId.Value, FormatoTelegram.Mensaje("✅", "Telegram vinculado", "Aquí recibirás las alertas, los incidentes y los escalamientos de tu nivel."), ct: ct).ConfigureAwait(false);
        return null;
    }

    // ───────────── Inicio de sesión ─────────────

    public async Task<ResultadoLogin> LoginAsync(string? email, string? password, string? ip, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password)) return new(PasoLogin.CredencialesInvalidas, null);
        var correoNormalizado = email.Trim().ToLowerInvariant();
        var usuario = await db.Usuarios.Find(u => u.Email == correoNormalizado).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (usuario is null)
        {
            _hasher.HashPassword(new UsuarioDoc(), password); // tiempo similar: no revela si el correo existe
            return new(PasoLogin.CredencialesInvalidas, null);
        }
        if (usuario.BloqueadoHasta > DateTime.UtcNow) return new(PasoLogin.Bloqueado, null, usuario.BloqueadoHasta);

        var resultado = _hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, password);
        if (resultado == PasswordVerificationResult.Failed)
        {
            var intentos = usuario.IntentosFallidos + 1;
            var bloqueo = intentos >= MaxIntentosLogin ? DateTime.UtcNow + DuracionBloqueo : (DateTime?)null;
            await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
                .Set(u => u.IntentosFallidos, bloqueo is null ? intentos : 0)
                .Set(u => u.BloqueadoHasta, bloqueo), cancellationToken: ct).ConfigureAwait(false);
            await auditoria.RegistrarAsync(bloqueo is null ? "login.fallido" : "login.bloqueado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return bloqueo is null ? new(PasoLogin.CredencialesInvalidas, null) : new(PasoLogin.Bloqueado, null, bloqueo);
        }

        if (usuario.IntentosFallidos > 0 || resultado == PasswordVerificationResult.SuccessRehashNeeded)
        {
            var update = Builders<UsuarioDoc>.Update.Set(u => u.IntentosFallidos, 0);
            if (resultado == PasswordVerificationResult.SuccessRehashNeeded) update = update.Set(u => u.PasswordHash, _hasher.HashPassword(usuario, password));
            await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, update, cancellationToken: ct).ConfigureAwait(false);
        }

        if (!usuario.Activo) return new(PasoLogin.Inactivo, null);
        if (!usuario.EmailVerificado) return new(PasoLogin.FaltaCorreo, usuario);
        if (!usuario.Telegram.Verificado && usuario.Rol != Roles.Admin) return new(PasoLogin.FaltaTelegram, usuario);
        if (usuario.DebeCambiarPassword) return new(PasoLogin.CambiarPassword, usuario);
        return new(Estado(usuario).Configurado ? PasoLogin.Mfa : PasoLogin.ConfigurarMfa, usuario);
    }

    public async Task<UsuarioDoc?> BuscarAsync(string usuarioId, CancellationToken ct) =>
        ObjectId.TryParse(usuarioId, out var id) ? await db.Usuarios.Find(u => u.Id == id).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;

    public async Task<string?> CambiarPasswordInicialAsync(UsuarioDoc usuario, string? nueva, string? ip, CancellationToken ct)
    {
        if (ReglasRegistro.ValidarPassword(nueva, usuario.Email) is { } error) return error;
        if (_hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, nueva!) != PasswordVerificationResult.Failed)
            return "La nueva contraseña debe ser distinta de la temporal.";
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.PasswordHash, _hasher.HashPassword(usuario, nueva!))
            .Set(u => u.DebeCambiarPassword, false)
            .Set(u => u.SelloSeguridad, Guid.NewGuid().ToString("N")), cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.password_cambiada", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return null;
    }

    // ───────────── MFA ─────────────

    public const string MetodoApp = "app";
    public const string MetodoCorreo = "correo";
    private static readonly TimeSpan VigenciaCodigoCorreo = TimeSpan.FromMinutes(10);
    private const int MaxEnviosCorreo = 3;
    private const int MaxFallosMfa = 5;

    public static EstadoMfa Estado(UsuarioDoc u)
    {
        ArgumentNullException.ThrowIfNull(u);
        var preferido = u.Mfa.Preferido;
        if ((preferido == MetodoApp && !u.Mfa.Activo) || (preferido == MetodoCorreo && !u.Mfa.CorreoActivo) || preferido is not (MetodoApp or MetodoCorreo))
            preferido = u.Mfa.Activo ? MetodoApp : u.Mfa.CorreoActivo ? MetodoCorreo : null;
        return new EstadoMfa(u.Mfa.Activo, u.Mfa.CorreoActivo, preferido);
    }

    /// <summary>Envía un código de 6 dígitos al correo de la cuenta. False si ya se enviaron 3 en 10 minutos.</summary>
    public async Task<bool> EnviarCodigoCorreoAsync(UsuarioDoc usuario, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var ahora = DateTime.UtcNow;
        if (EnviosPermitidos(usuario.Mfa.EnviosCorreo, ahora, VigenciaCodigoCorreo, MaxEnviosCorreo) is not { } recientes) return false;

        var codigo = Cifrado.Codigo6();
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.CodigoCorreoHash, Cifrado.Hash(codigo))
            .Set(u => u.Mfa.CodigoCorreoExpira, ahora + VigenciaCodigoCorreo)
            .Set(u => u.Mfa.CodigoCorreoIntentos, 0)
            .Set(u => u.Mfa.EnviosCorreo, recientes), cancellationToken: ct).ConfigureAwait(false);
        var (asunto, html, texto) = PlantillasCorreo.CodigoVerificacion(usuario.Nombre, codigo);
        await correo.EnviarAsync(usuario.Email, asunto, html, texto, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.mfa_codigo_correo_enviado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Comprueba un código del método indicado (o un código de recuperación). 5 errores seguidos bloquean el
    /// segundo factor 15 minutos; un acierto reinicia el contador.
    /// </summary>
    public async Task<ResultadoCodigo> ComprobarCodigoAsync(UsuarioDoc usuario, string? metodo, string? codigo, string? ip, CancellationToken ct, string evento = "login")
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual is null) return ResultadoCodigo.Incorrecto;
        if (actual.Mfa.BloqueoHasta > DateTime.UtcNow) return ResultadoCodigo.Bloqueado;

        var resultado = metodo == MetodoCorreo
            ? await ComprobarCorreoAsync(actual, codigo, ct).ConfigureAwait(false)
            : ResultadoCodigo.Incorrecto;
        if (resultado != ResultadoCodigo.Correcto && await VerificarMfaAsync(actual, codigo, ip, ct, evento).ConfigureAwait(false))
            resultado = ResultadoCodigo.Correcto;

        if (resultado == ResultadoCodigo.Correcto)
        {
            await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
                .Set(u => u.Mfa.Fallos, 0).Set(u => u.Mfa.BloqueoHasta, null).Set(u => u.UltimaConexion, DateTime.UtcNow),
                cancellationToken: ct).ConfigureAwait(false);
            if (metodo == MetodoCorreo) await auditoria.RegistrarAsync($"{evento}.mfa_correo_ok", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return resultado;
        }

        var fallos = actual.Mfa.Fallos + 1;
        var bloqueo = fallos >= MaxFallosMfa ? DateTime.UtcNow + DuracionBloqueo : (DateTime?)null;
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.Fallos, bloqueo is null ? fallos : 0).Set(u => u.Mfa.BloqueoHasta, bloqueo),
            cancellationToken: ct).ConfigureAwait(false);
        if (bloqueo is not null) await auditoria.RegistrarAsync($"{evento}.mfa_bloqueado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return bloqueo is not null ? ResultadoCodigo.Bloqueado : resultado;
    }

    public static string Mensaje(ResultadoCodigo resultado) => resultado switch
    {
        ResultadoCodigo.Vencido => "El código venció o ya se usó. Pide uno nuevo.",
        ResultadoCodigo.Bloqueado => "Demasiados códigos incorrectos. Espera 15 minutos e intenta de nuevo.",
        _ => "El código no es correcto.",
    };

    private async Task<ResultadoCodigo> ComprobarCorreoAsync(UsuarioDoc actual, string? codigo, CancellationToken ct)
    {
        var evaluado = EvaluarCodigoCorreo(actual.Mfa.CodigoCorreoHash, actual.Mfa.CodigoCorreoExpira, actual.Mfa.CodigoCorreoIntentos, codigo, DateTime.UtcNow);
        if (evaluado == ResultadoCodigo.Vencido) return evaluado;
        if (evaluado == ResultadoCodigo.Correcto)
        {
            // Condición sobre la huella: dos peticiones simultáneas con el mismo código no pasan ambas.
            var r = await db.Usuarios.UpdateOneAsync(u => u.Id == actual.Id && u.Mfa.CodigoCorreoHash == actual.Mfa.CodigoCorreoHash,
                Builders<UsuarioDoc>.Update.Set(u => u.Mfa.CodigoCorreoHash, null).Set(u => u.Mfa.CodigoCorreoExpira, null),
                cancellationToken: ct).ConfigureAwait(false);
            return r.ModifiedCount == 1 ? ResultadoCodigo.Correcto : ResultadoCodigo.Vencido;
        }
        await db.Usuarios.UpdateOneAsync(u => u.Id == actual.Id, Builders<UsuarioDoc>.Update.Inc(u => u.Mfa.CodigoCorreoIntentos, 1),
            cancellationToken: ct).ConfigureAwait(false);
        return ResultadoCodigo.Incorrecto;
    }

    /// <summary>
    /// Envíos dentro de la ventana más el nuevo, o null si ya se alcanzó el máximo (límite de envíos de códigos).
    /// </summary>
    public static List<DateTime>? EnviosPermitidos(IEnumerable<DateTime> envios, DateTime ahora, TimeSpan ventana, int maximo)
    {
        ArgumentNullException.ThrowIfNull(envios);
        var recientes = envios.Where(e => ahora - e < ventana).ToList();
        if (recientes.Count >= maximo) return null;
        recientes.Add(ahora);
        return recientes;
    }

    /// <summary>Evalúa un código de 6 dígitos enviado por correo contra su huella, vigencia e intentos.</summary>
    public static ResultadoCodigo EvaluarCodigoCorreo(string? hash, DateTime? expira, int intentos, string? codigo, DateTime ahora)
    {
        if (hash is null || expira is null || expira < ahora || intentos >= MaxIntentosCodigo) return ResultadoCodigo.Vencido;
        var limpio = codigo?.Trim() ?? "";
        return limpio.Length == 6 && Cifrado.IgualesTiempoConstante(hash, Cifrado.Hash(limpio)) ? ResultadoCodigo.Correcto : ResultadoCodigo.Incorrecto;
    }

    // ───────────── "Perdí mi autenticador" ─────────────

    public static readonly TimeSpan VigenciaRecuperacionMfa = TimeSpan.FromMinutes(15);
    private const int MaxEnviosRecuperacion = 3;

    /// <summary>
    /// Envía un código de 6 dígitos al correo de la cuenta aunque el método correo no esté activo (el usuario ya
    /// superó la contraseña). False si se alcanzó el límite de envíos.
    /// </summary>
    public async Task<bool> EnviarCodigoRecuperacionMfaAsync(UsuarioDoc usuario, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var ahora = DateTime.UtcNow;
        if (EnviosPermitidos(usuario.Mfa.EnviosRecuperacion, ahora, VigenciaRecuperacionMfa, MaxEnviosRecuperacion) is not { } recientes)
        {
            await auditoria.RegistrarAsync("cuenta.mfa_recuperacion_limite", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return false;
        }

        var codigo = Cifrado.Codigo6();
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.RecuperacionHash, Cifrado.Hash(codigo))
            .Set(u => u.Mfa.RecuperacionExpira, ahora + VigenciaRecuperacionMfa)
            .Set(u => u.Mfa.RecuperacionIntentos, 0)
            .Set(u => u.Mfa.EnviosRecuperacion, recientes), cancellationToken: ct).ConfigureAwait(false);
        var (asunto, html, texto) = PlantillasCorreo.CodigoRecuperacionMfa(usuario.Nombre, codigo);
        await correo.EnviarAsync(usuario.Email, asunto, html, texto, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.mfa_recuperacion_solicitada", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Comprueba el código de "Perdí mi autenticador". Cuenta en el mismo bloqueo del segundo factor; un acierto
    /// consume el código y solo habilita configurar un autenticador nuevo (no da sesión por sí solo).
    /// </summary>
    public async Task<ResultadoCodigo> ComprobarCodigoRecuperacionMfaAsync(UsuarioDoc usuario, string? codigo, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual is null) return ResultadoCodigo.Incorrecto;
        if (actual.Mfa.BloqueoHasta > DateTime.UtcNow) return ResultadoCodigo.Bloqueado;

        var resultado = EvaluarCodigoCorreo(actual.Mfa.RecuperacionHash, actual.Mfa.RecuperacionExpira, actual.Mfa.RecuperacionIntentos, codigo, DateTime.UtcNow);
        if (resultado == ResultadoCodigo.Vencido) return resultado;
        if (resultado == ResultadoCodigo.Correcto)
        {
            // Condición sobre la huella: un solo uso aunque lleguen dos peticiones a la vez.
            var r = await db.Usuarios.UpdateOneAsync(u => u.Id == actual.Id && u.Mfa.RecuperacionHash == actual.Mfa.RecuperacionHash,
                Builders<UsuarioDoc>.Update.Set(u => u.Mfa.RecuperacionHash, null).Set(u => u.Mfa.RecuperacionExpira, null)
                    .Set(u => u.Mfa.Fallos, 0).Set(u => u.Mfa.BloqueoHasta, null),
                cancellationToken: ct).ConfigureAwait(false);
            if (r.ModifiedCount != 1) return ResultadoCodigo.Vencido;
            await auditoria.RegistrarAsync("cuenta.mfa_recuperacion_ok", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return ResultadoCodigo.Correcto;
        }

        var fallos = actual.Mfa.Fallos + 1;
        var bloqueo = fallos >= MaxFallosMfa ? DateTime.UtcNow + DuracionBloqueo : (DateTime?)null;
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Inc(u => u.Mfa.RecuperacionIntentos, 1)
            .Set(u => u.Mfa.Fallos, bloqueo is null ? fallos : 0).Set(u => u.Mfa.BloqueoHasta, bloqueo),
            cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync(bloqueo is null ? "cuenta.mfa_recuperacion_fallida" : "cuenta.mfa_recuperacion_bloqueada", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return bloqueo is not null ? ResultadoCodigo.Bloqueado : ResultadoCodigo.Incorrecto;
    }

    /// <summary>
    /// Tras "Perdí mi autenticador": genera el secreto del autenticador nuevo (pendiente hasta confirmarlo con
    /// ConfirmarCambioMfaAsync, que entrega códigos de recuperación nuevos y cierra las demás sesiones).
    /// </summary>
    public async Task<ConfiguracionMfa> IniciarReconfiguracionMfaAsync(UsuarioDoc usuario, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        return await SecretoPendienteAsync(usuario, ct).ConfigureAwait(false);
    }

    private async Task<ConfiguracionMfa> SecretoPendienteAsync(UsuarioDoc usuario, CancellationToken ct)
    {
        var secreto = Mfa.NuevoSecreto();
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.SecretoPendienteCifrado, cifrado.Cifrar(secreto))
            .Set(u => u.Mfa.PendienteExpira, DateTime.UtcNow.AddMinutes(10)), cancellationToken: ct).ConfigureAwait(false);
        return new ConfiguracionMfa(secreto, Mfa.UriConfiguracion(secreto, usuario.Email));
    }

    /// <summary>
    /// Activa el código por correo con el primer código correcto. Si es el primer método de la cuenta, devuelve
    /// 10 códigos de recuperación nuevos (se muestran una sola vez); si ya tenía la app, una lista vacía.
    /// </summary>
    public async Task<(IReadOnlyList<string>? Codigos, string? Error)> ActivarCorreoAsync(UsuarioDoc usuario, string? codigo, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual is null || actual.Mfa.CorreoActivo) return (null, "El código por correo ya está activo.");
        if (actual.Mfa.BloqueoHasta > DateTime.UtcNow) return (null, Mensaje(ResultadoCodigo.Bloqueado));
        var resultado = await ComprobarCorreoAsync(actual, codigo, ct).ConfigureAwait(false);
        if (resultado != ResultadoCodigo.Correcto) return (null, Mensaje(resultado));

        var primerMetodo = !Estado(actual).Configurado;
        var recuperacion = primerMetodo ? Mfa.CodigosRecuperacion() : [];
        var update = Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.CorreoActivo, true)
            .Set(u => u.Mfa.Fallos, 0)
            .Set(u => u.UltimaConexion, DateTime.UtcNow);
        if (primerMetodo)
            update = update
                .Set(u => u.Mfa.Preferido, MetodoCorreo)
                .Set(u => u.Mfa.CodigosRecuperacionHash, recuperacion.Select(c => Cifrado.Hash(Mfa.NormalizarCodigoRecuperacion(c))).ToList())
                .Set(u => u.Mfa.CodigosPendientesCifrado, null)
                .Set(u => u.SelloSeguridad, Guid.NewGuid().ToString("N"));
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, update, cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.mfa_correo_activado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return (recuperacion, null);
    }

    public async Task<bool> PreferirAsync(UsuarioDoc usuario, string? metodo, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var estado = Estado(usuario);
        if (!((metodo == MetodoApp && estado.App) || (metodo == MetodoCorreo && estado.Correo))) return false;
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update.Set(u => u.Mfa.Preferido, metodo), cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.mfa_preferido", usuario.Id, ip, metodo, ct: ct).ConfigureAwait(false);
        return true;
    }

    public async Task<ConfiguracionMfa> IniciarMfaAsync(UsuarioDoc usuario, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        // Con la app ya activa, cambiarla es otro flujo (IniciarCambioMfaAsync): aquí no se pisa el secreto.
        if (usuario.Mfa.Activo) throw new InvalidOperationException("La app autenticadora ya está activa.");
        var secreto = Mfa.NuevoSecreto();
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.SecretoCifrado, cifrado.Cifrar(secreto))
            .Set(u => u.Mfa.Activo, false), cancellationToken: ct).ConfigureAwait(false);
        return new ConfiguracionMfa(secreto, Mfa.UriConfiguracion(secreto, usuario.Email));
    }

    /// <summary>Activa el MFA con el primer código correcto y devuelve los 10 códigos de recuperación (se muestran una sola vez).</summary>
    public async Task<IReadOnlyList<string>?> ActivarMfaAsync(UsuarioDoc usuario, string? codigo, string? ip, CancellationToken ct)
    {
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual?.Mfa.SecretoCifrado is null || actual.Mfa.Activo) return null;
        var paso = Mfa.Verificar(cifrado.Descifrar(actual.Mfa.SecretoCifrado), codigo, actual.Mfa.UltimoPaso);
        if (paso is null) return null;

        var primerMetodo = !actual.Mfa.CorreoActivo;
        var recuperacion = primerMetodo ? Mfa.CodigosRecuperacion() : [];
        var update = Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.Activo, true)
            .Set(u => u.Mfa.UltimoPaso, paso.Value)
            .Set(u => u.UltimaConexion, DateTime.UtcNow);
        if (primerMetodo)
            update = update
                .Set(u => u.Mfa.Preferido, MetodoApp)
                .Set(u => u.Mfa.CodigosRecuperacionHash, recuperacion.Select(c => Cifrado.Hash(Mfa.NormalizarCodigoRecuperacion(c))).ToList())
                .Set(u => u.Mfa.CodigosPendientesCifrado, null)
                .Set(u => u.SelloSeguridad, Guid.NewGuid().ToString("N"));
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, update, cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.mfa_activado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return recuperacion;
    }

    /// <summary>
    /// Cambiar de app autenticadora (teléfono nuevo) desde "Mi cuenta". Exige contraseña y el código actual (o uno de
    /// recuperación, si se perdió el teléfono). El secreto nuevo queda pendiente 10 minutos: el actual sigue valiendo
    /// hasta que se confirme con un código de la app nueva.
    /// </summary>
    public async Task<(ConfiguracionMfa? Configuracion, string? Error)> IniciarCambioMfaAsync(UsuarioDoc usuario, string? password, string? codigo, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        if (string.IsNullOrEmpty(password) || _hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, password) == PasswordVerificationResult.Failed)
        {
            await auditoria.RegistrarAsync("cuenta.mfa_cambio_fallido", usuario.Id, ip, "contraseña", ct: ct).ConfigureAwait(false);
            return (null, "La contraseña no es correcta.");
        }
        if (!await VerificarMfaAsync(usuario, codigo, ip, ct, "mfa_cambio").ConfigureAwait(false))
            return (null, "El código actual no es correcto.");

        return (await SecretoPendienteAsync(usuario, ct).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Confirma la app nueva (cambio desde Mi cuenta o tras "Perdí mi autenticador"): reemplaza el secreto, genera
    /// códigos de recuperación nuevos y cierra las demás sesiones.
    /// </summary>
    public async Task<(IReadOnlyList<string>? Codigos, string? Error)> ConfirmarCambioMfaAsync(UsuarioDoc usuario, string? codigo, string? ip, CancellationToken ct, string evento = "cuenta.mfa_cambiado")
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual?.Mfa.SecretoPendienteCifrado is null || actual.Mfa.PendienteExpira < DateTime.UtcNow)
            return (null, "El proceso venció (10 minutos). Empieza de nuevo.");
        var secreto = cifrado.Descifrar(actual.Mfa.SecretoPendienteCifrado);
        var paso = Mfa.Verificar(secreto, codigo, 0);
        if (paso is null) return (null, "El código de la app nueva no es correcto. Revisa que hayas escaneado el QR nuevo.");

        var recuperacion = Mfa.CodigosRecuperacion();
        await db.Usuarios.UpdateOneAsync(u => u.Id == usuario.Id, Builders<UsuarioDoc>.Update
            .Set(u => u.Mfa.SecretoCifrado, actual.Mfa.SecretoPendienteCifrado)
            .Set(u => u.Mfa.SecretoPendienteCifrado, null)
            .Set(u => u.Mfa.PendienteExpira, null)
            .Set(u => u.Mfa.Activo, true)
            .Set(u => u.Mfa.UltimoPaso, paso.Value)
            .Set(u => u.Mfa.CodigosRecuperacionHash, recuperacion.Select(c => Cifrado.Hash(Mfa.NormalizarCodigoRecuperacion(c))).ToList())
                .Set(u => u.Mfa.CodigosPendientesCifrado, null)
            .Set(u => u.SelloSeguridad, Guid.NewGuid().ToString("N")), cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync(evento, usuario.Id, ip, ct: ct).ConfigureAwait(false);
        if (usuario.Telegram is { Verificado: true, ChatId: { } chat })
        {
            try
            {
                await telegram.EnviarAsync(chat,
                    FormatoTelegram.Mensaje("🔐", "App autenticadora nueva",
                        $"Se configuró una app autenticadora nueva en tu cuenta. La anterior ya no sirve y se cerraron las demás sesiones.\n\n<i>{FormatoTelegram.Fecha(DateTime.UtcNow)} · hora de Colombia</i>\n<b>Si no fuiste tú, avisa al administrador de inmediato.</b>"),
                    ct: ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // El cambio ya se aplicó; el aviso es complementario.
            }
        }
        return (recuperacion, null);
    }

    /// <summary>Verifica el segundo factor: código de la app o un código de recuperación (se consume).</summary>
    public async Task<bool> VerificarMfaAsync(UsuarioDoc usuario, string? codigo, string? ip, CancellationToken ct, string evento = "login")
    {
        var actual = await db.Usuarios.Find(u => u.Id == usuario.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (actual is null || string.IsNullOrWhiteSpace(codigo)) return false;

        // Sin app activa (cuenta solo con correo) se aceptan igual los códigos de recuperación.
        var paso = actual.Mfa.Activo && actual.Mfa.SecretoCifrado is not null
            ? Mfa.Verificar(cifrado.Descifrar(actual.Mfa.SecretoCifrado), codigo.Trim(), actual.Mfa.UltimoPaso)
            : null;
        if (paso is not null)
        {
            // Condición sobre ultimo_paso: dos peticiones simultáneas con el mismo código no pasan ambas.
            var r = await db.Usuarios.UpdateOneAsync(
                u => u.Id == usuario.Id && u.Mfa.UltimoPaso < paso.Value,
                Builders<UsuarioDoc>.Update.Set(u => u.Mfa.UltimoPaso, paso.Value).Set(u => u.UltimaConexion, DateTime.UtcNow),
                cancellationToken: ct).ConfigureAwait(false);
            if (r.ModifiedCount == 1)
            {
                await auditoria.RegistrarAsync($"{evento}.mfa_ok", usuario.Id, ip, ct: ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }

        var hash = Cifrado.Hash(Mfa.NormalizarCodigoRecuperacion(codigo));
        var consumido = await db.Usuarios.UpdateOneAsync(
            u => u.Id == usuario.Id && u.Mfa.CodigosRecuperacionHash.Contains(hash),
            Builders<UsuarioDoc>.Update.Pull(u => u.Mfa.CodigosRecuperacionHash, hash).Set(u => u.UltimaConexion, DateTime.UtcNow),
            cancellationToken: ct).ConfigureAwait(false);
        if (consumido.ModifiedCount == 1)
        {
            await auditoria.RegistrarAsync($"{evento}.mfa_codigo_recuperacion", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return true;
        }
        await auditoria.RegistrarAsync($"{evento}.mfa_fallido", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return false;
    }

    // ───────────── Cambio y restablecimiento de contraseña ─────────────

    private static readonly TimeSpan VigenciaRestablecer = TimeSpan.FromHours(1);
    private const int MaxSolicitudesRestablecer = 3;

    /// <summary>
    /// Cambio con sesión iniciada: exige la contraseña actual. Cierra las demás sesiones (nuevo sello) y genera
    /// códigos de recuperación nuevos, que anulan todos los anteriores en ese momento y se muestran al guardar.
    /// </summary>
    public async Task<(string? Error, IReadOnlyList<string>? Codigos)> CambiarPasswordAsync(UsuarioDoc usuario, string? actual, string? nueva, string? ip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        if (string.IsNullOrEmpty(actual) || _hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, actual) == PasswordVerificationResult.Failed)
        {
            await auditoria.RegistrarAsync("cuenta.password_cambio_fallido", usuario.Id, ip, ct: ct).ConfigureAwait(false);
            return ("La contraseña actual no es correcta.", null);
        }
        if (ReglasRegistro.ValidarPassword(nueva, usuario.Email) is { } error) return (error, null);
        if (string.Equals(actual, nueva, StringComparison.Ordinal)) return ("La nueva contraseña debe ser distinta de la actual.", null);

        var codigos = Estado(usuario).Configurado ? Mfa.CodigosRecuperacion() : null;
        await GuardarPasswordAsync(usuario, nueva!, codigos, pendientes: false, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.password_cambiada", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        if (codigos is not null) await auditoria.RegistrarAsync("cuenta.codigos_recuperacion_regenerados", usuario.Id, ip, "cambio de contraseña", ct: ct).ConfigureAwait(false);
        await AvisarCambioAsync(usuario, codigos is not null, ct).ConfigureAwait(false);
        return (null, codigos);
    }

    /// <summary>
    /// "Olvidé mi contraseña": envía un enlace de un solo uso (1 hora). Nunca revela si el correo existe.
    /// Devuelve el enlace solo cuando el correo es simulado (desarrollo), para poder probar el flujo.
    /// </summary>
    public async Task<string?> SolicitarRestablecimientoAsync(string? email, string? ip, CancellationToken ct)
    {
        if (ReglasRegistro.ValidarEmail(email) is not null) return null;
        var correoNormalizado = email!.Trim().ToLowerInvariant();
        var usuario = await db.Usuarios.Find(u => u.Email == correoNormalizado && u.Activo && u.EmailVerificado).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (usuario is null) return null;

        var vigentes = await db.Verificaciones.CountDocumentsAsync(
            v => v.UsuarioId == usuario.Id && v.Tipo == TipoVerificacion.Restablecer && v.Expira > DateTime.UtcNow, cancellationToken: ct).ConfigureAwait(false);
        if (vigentes >= MaxSolicitudesRestablecer) return null;

        var token = Cifrado.TokenAleatorio();
        await db.Verificaciones.InsertOneAsync(new VerificacionDoc
        {
            UsuarioId = usuario.Id,
            Tipo = TipoVerificacion.Restablecer,
            TokenHash = Cifrado.Hash(token),
            Expira = DateTime.UtcNow + VigenciaRestablecer,
            Creado = DateTime.UtcNow,
        }, cancellationToken: ct).ConfigureAwait(false);

        var enlace = $"{opciones.UrlWeb.TrimEnd('/')}/restablecer?token={token}";
        var (asunto, html, texto) = PlantillasCorreo.RestablecerPassword(usuario.Nombre, enlace);
        await correo.EnviarAsync(usuario.Email, asunto, html, texto, ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.restablecimiento_solicitado", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        return correo.EnviaDeVerdad ? null : enlace;
    }

    /// <summary>Valida la contraseña nueva del restablecimiento y su confirmación (si se envía).</summary>
    public static string? ValidarNuevaPassword(string? nueva, string? confirmacion, string email)
    {
        if (ReglasRegistro.ValidarPassword(nueva, email) is { } error) return error;
        return confirmacion is not null && !string.Equals(nueva, confirmacion, StringComparison.Ordinal) ? "Las contraseñas no coinciden." : null;
    }

    /// <summary>
    /// Restablece con el enlace del correo: solo contraseña nueva y su confirmación. El enlace es de un solo uso
    /// (se consume de forma atómica); se cierran todas las sesiones y el segundo factor sigue activo, así que
    /// quien solo acceda al correo no puede entrar sin él.
    /// </summary>
    public async Task<string?> RestablecerPasswordAsync(string? token, string? nueva, string? confirmacion, string? ip, CancellationToken ct)
    {
        const string Invalido = "El enlace no es válido o ya venció. Solicita uno nuevo.";
        if (string.IsNullOrWhiteSpace(token)) return Invalido;
        var hash = Cifrado.Hash(token);
        var v = await db.Verificaciones.Find(x => x.TokenHash == hash && x.Tipo == TipoVerificacion.Restablecer && x.Expira > DateTime.UtcNow)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (v is null) return Invalido;
        var usuario = await db.Usuarios.Find(u => u.Id == v.UsuarioId && u.Activo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (usuario is null) return Invalido;

        // Un error de validación no consume el enlace: la persona corrige y vuelve a intentar.
        if (ValidarNuevaPassword(nueva, confirmacion, usuario.Email) is { } error) return error;

        // Consumo atómico: dos envíos simultáneos con el mismo enlace no pasan ambos.
        if (await db.Verificaciones.FindOneAndDeleteAsync(x => x.Id == v.Id, cancellationToken: ct).ConfigureAwait(false) is null) return Invalido;
        await db.Verificaciones.DeleteManyAsync(x => x.UsuarioId == usuario.Id && x.Tipo == TipoVerificacion.Restablecer, ct).ConfigureAwait(false);
        // Códigos de recuperación nuevos: los anteriores dejan de servir ya. Quien solo tiene el enlace del correo no
        // los ve: quedan cifrados y se muestran una sola vez después del siguiente ingreso con el segundo factor.
        var codigos = Estado(usuario).Configurado ? Mfa.CodigosRecuperacion() : null;
        await GuardarPasswordAsync(usuario, nueva!, codigos, pendientes: true, ct, desbloquear: true).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.password_restablecida", usuario.Id, ip, ct: ct).ConfigureAwait(false);
        if (codigos is not null) await auditoria.RegistrarAsync("cuenta.codigos_recuperacion_regenerados", usuario.Id, ip, "restablecimiento", ct: ct).ConfigureAwait(false);
        await AvisarCambioAsync(usuario, codigos is not null, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Huellas de una lista de códigos de recuperación (lo único que se guarda de ellos).</summary>
    public static List<string> HuellasRecuperacion(IEnumerable<string> codigos) =>
        codigos.Select(c => Cifrado.Hash(Mfa.NormalizarCodigoRecuperacion(c))).ToList();

    /// <summary>Texto con el que se guardan cifrados los códigos pendientes de mostrar (uno por línea).</summary>
    public static string UnirCodigos(IEnumerable<string> codigos) => string.Join('\n', codigos);

    public static IReadOnlyList<string> SepararCodigos(string? texto) =>
        (texto ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private async Task GuardarPasswordAsync(UsuarioDoc usuario, string nueva, IReadOnlyList<string>? codigos, bool pendientes, CancellationToken ct, bool desbloquear = false)
    {
        var u = Builders<UsuarioDoc>.Update
            .Set(x => x.PasswordHash, _hasher.HashPassword(usuario, nueva))
            .Set(x => x.DebeCambiarPassword, false)
            .Set(x => x.SelloSeguridad, Guid.NewGuid().ToString("N"));
        if (desbloquear) u = u.Set(x => x.IntentosFallidos, 0).Set(x => x.BloqueadoHasta, null);
        if (codigos is not null)
            u = u.Set(x => x.Mfa.CodigosRecuperacionHash, HuellasRecuperacion(codigos))
                 .Set(x => x.Mfa.CodigosPendientesCifrado, pendientes ? cifrado.Cifrar(UnirCodigos(codigos)) : null);
        await db.Usuarios.UpdateOneAsync(x => x.Id == usuario.Id, u, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Códigos de recuperación generados en un restablecimiento y aún no mostrados: se entregan una sola vez,
    /// después de un ingreso completo (contraseña y segundo factor), y se borran en ese mismo momento.
    /// </summary>
    public async Task<IReadOnlyList<string>?> TomarCodigosPendientesAsync(UsuarioDoc usuario, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usuario);
        var antes = await db.Usuarios.FindOneAndUpdateAsync(
            Builders<UsuarioDoc>.Filter.Where(u => u.Id == usuario.Id && u.Mfa.CodigosPendientesCifrado != null),
            Builders<UsuarioDoc>.Update.Set(u => u.Mfa.CodigosPendientesCifrado, null),
            new FindOneAndUpdateOptions<UsuarioDoc> { ReturnDocument = ReturnDocument.Before }, ct).ConfigureAwait(false);
        return antes?.Mfa.CodigosPendientesCifrado is { } cifrados ? SepararCodigos(cifrado.Descifrar(cifrados)) : null;
    }

    /// <summary>Aviso por Telegram: si la persona no hizo el cambio, se entera de inmediato.</summary>
    private async Task AvisarCambioAsync(UsuarioDoc usuario, bool codigosNuevos, CancellationToken ct)
    {
        if (usuario.Telegram is not { Verificado: true, ChatId: { } chat }) return;
        try
        {
            await telegram.EnviarAsync(chat,
                FormatoTelegram.Mensaje("🔐", "Tu contraseña cambió",
                    $"Se cerraron las demás sesiones{(codigosNuevos ? " y tus códigos de recuperación anteriores ya no sirven (los nuevos solo se ven en la plataforma)" : "")}.\n\n<i>{FormatoTelegram.Fecha(DateTime.UtcNow)} · hora de Colombia</i>\n<b>Si no fuiste tú, avisa al administrador de inmediato.</b>"),
                ct: ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // El cambio ya se hizo; el aviso es complementario.
        }
    }

    // ───────────── Admin semilla ─────────────

    /// <summary>Crea el admin inicial si no existe (correo y contraseña temporal de variables de entorno).</summary>
    public async Task<bool> SembrarAdminAsync(string? email, string? passwordTemporal, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(passwordTemporal)) return false;
        if (await db.Usuarios.Find(u => u.Rol == Roles.Admin).AnyAsync(ct).ConfigureAwait(false)) return false;

        var admin = new UsuarioDoc
        {
            Id = ObjectId.GenerateNewId(),
            Nombre = "Administrador",
            Email = email.Trim().ToLowerInvariant(),
            EmailVerificado = true,
            Rol = Roles.Admin,
            NivelTecnico = Roles.Admin,
            DebeCambiarPassword = true,
            Creado = DateTime.UtcNow,
        };
        admin.PasswordHash = _hasher.HashPassword(admin, passwordTemporal);
        await db.Usuarios.InsertOneAsync(admin, cancellationToken: ct).ConfigureAwait(false);
        await auditoria.RegistrarAsync("cuenta.admin_semilla_creado", admin.Id, null, ct: ct).ConfigureAwait(false);
        return true;
    }
}

public sealed record OpcionesCuentas(string UrlWeb, string UsuarioBot);
