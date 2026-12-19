using System.Net;

namespace SysPulse.Infrastructure.Correo;

/// <summary>
/// Plantillas HTML de correo: CSS en línea, una columna, sin JavaScript, sin fuentes ni imágenes remotas,
/// con versión en texto plano. Mismos colores de la plataforma (sección 7).
/// </summary>
public static class PlantillasCorreo
{
    /// <summary>Nombre descriptivo del portal: asunto, encabezado y pie de todos los correos.</summary>
    public const string NombrePortal = "Monitoreo e incidentes TI";

    /// <summary>
    /// Nombre del remitente de todos los correos: siempre el nombre descriptivo del portal. BREVO_SENDER_NAME de la
    /// nube se ignora (puede seguir con el nombre interno anterior); el correo remitente sí sale de la configuración.
    /// </summary>
    public static string NombreRemitente(string? configurado)
    {
        _ = configurado;
        return NombrePortal;
    }

    private const string Fuente = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Arial,sans-serif";
    private const string Mono = "ui-monospace,'SFMono-Regular',Menlo,Consolas,'Liberation Mono',monospace";

    private static string E(string? texto) => WebUtility.HtmlEncode(texto ?? "");

    // ── Componentes (todo texto de personas se escapa con E antes de llegar aquí) ──

    private static string Titulo(string texto) =>
        $"""<h1 style="margin:0 0 12px;font-size:22px;line-height:1.3;font-weight:700;color:#0B1F3A">{E(texto)}</h1>""";

    private static string Parrafo(string html) =>
        $"""<p style="margin:0 0 14px;font-size:15px;line-height:1.6;color:#33415C">{html}</p>""";

    private static string Codigo(string codigo, string vence) =>
        $"""
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:6px 0 18px"><tr>
        <td align="center" style="padding:22px 16px;background:#F4F6FA;border:1px solid #DDE3EC;border-radius:12px">
        <div style="font-family:{Mono};font-size:34px;line-height:1.1;font-weight:700;letter-spacing:10px;padding-left:10px;color:#0B3A7E">{E(codigo)}</div>
        <div style="margin-top:10px;font-size:12px;color:#5F6B80">{E(vence)}</div></td></tr></table>
        """;

    private static string Boton(string texto, string url) =>
        $"""
        <table role="presentation" cellpadding="0" cellspacing="0" style="margin:16px 0 14px"><tr>
        <td style="border-radius:8px;background:#0B3A7E"><a href="{E(url)}" style="display:inline-block;padding:12px 24px;font-family:{Fuente};font-size:15px;font-weight:600;line-height:1.2;color:#FFFFFF;text-decoration:none;border-radius:8px">{E(texto)}</a></td></tr></table>
        <p style="margin:0 0 16px;font-size:12px;line-height:1.5;color:#5F6B80;word-break:break-all">Si el botón no abre, copia este enlace en el navegador:<br><a href="{E(url)}" style="color:#5F6B80">{E(url)}</a></p>
        """;

    private static string AvisoSeguridad(string texto) =>
        $"""
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:4px 0 6px"><tr>
        <td style="padding:12px 14px;background:#FFF8EB;border-left:3px solid #D97706;border-radius:6px;font-size:13px;line-height:1.55;color:#0B1F3A">&#128274; {E(texto)}</td></tr></table>
        """;

    /// <summary>Marco común: vista previa oculta, franja del tono, cabecera con la marca, tarjeta con sombra y pie.</summary>
    private static string Marco(string asunto, string previa, string contenido, string pie, string franja = "#E1251B") =>
        $"""
        <!doctype html><html lang="es"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="color-scheme" content="light"><meta name="supported-color-schemes" content="light"><title>{E(asunto)}</title></head>
        <body style="margin:0;padding:0;background:#F4F6FA;font-family:{Fuente};color:#0B1F3A;-webkit-text-size-adjust:100%">
        <div style="display:none;max-height:0;overflow:hidden;opacity:0;color:transparent">{E(previa)}</div>
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#F4F6FA;padding:32px 12px"><tr><td align="center">
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:580px;background:#FFFFFF;border:1px solid #DDE3EC;border-radius:14px;overflow:hidden;box-shadow:0 1px 2px rgba(11,31,58,.04),0 8px 24px rgba(11,31,58,.08)">
        <tr><td style="background:#0B2A5B;padding:20px 32px;color:#FFFFFF;font-size:17px;font-weight:700;letter-spacing:-0.01em">
          <span style="display:inline-block;width:10px;height:10px;border-radius:50%;background:#E1251B;margin-right:10px;vertical-align:middle"></span><span style="vertical-align:middle">{NombrePortal}</span></td></tr>
        <tr><td style="height:4px;line-height:4px;font-size:0;background:{franja}">&nbsp;</td></tr>
        <tr><td style="padding:30px 32px 14px">{contenido}</td></tr>
        <tr><td style="padding:18px 32px 24px;border-top:1px solid #DDE3EC;font-size:12px;line-height:1.6;color:#5F6B80">{pie}</td></tr>
        </table></td></tr></table></body></html>
        """;

    private const string PieAutomatico = "Correo automático de " + NombrePortal + ". No respondas a este mensaje.";

    /// <summary>"Perdí mi autenticador": código para configurar un autenticador nuevo (vence en 15 minutos).</summary>
    public static (string Asunto, string Html, string Texto) CodigoRecuperacionMfa(string nombre, string codigo)
    {
        var asunto = $"{codigo} es tu código para configurar un autenticador nuevo en {NombrePortal}";
        var html = Marco(asunto, "Tu código vence en 15 minutos y sirve una sola vez.",
            Titulo("Configura un autenticador nuevo")
            + Parrafo($"Hola, {E(nombre)}:")
            + Parrafo("Pediste configurar un autenticador nuevo porque perdiste el anterior.")
            + Codigo(codigo, "Vence en 15 minutos · sirve una sola vez")
            + AvisoSeguridad("Si no lo pediste, cambia tu contraseña de inmediato: alguien la conoce. Nunca te pediremos este código por otro medio."),
            PieAutomatico);
        var texto = $"Hola, {nombre}:\n\nTu código para configurar un autenticador nuevo en {NombrePortal} es {codigo}. Vence en 15 minutos y sirve una sola vez.\n\nSi no lo pediste, cambia tu contraseña de inmediato.";
        return (asunto, html, texto);
    }

    public static (string Asunto, string Html, string Texto) VerificarCorreo(string nombre, string enlace)
    {
        const string Asunto = "Confirma tu correo en Monitoreo e incidentes TI";
        var html = Marco(Asunto, "Confirma tu correo para activar tu cuenta. El enlace vence en 24 horas.",
            Titulo("Confirma tu correo")
            + Parrafo($"Hola, {E(nombre)}:")
            + Parrafo("Confirma tu correo para activar tu cuenta. El enlace vence en 24 horas.")
            + Boton("Confirmar correo", enlace),
            "Si no creaste una cuenta en Monitoreo e incidentes TI, ignora este mensaje. " + PieAutomatico);
        var texto = $"Hola, {nombre}:\n\nConfirma tu correo para activar tu cuenta en Monitoreo e incidentes TI (vence en 24 horas):\n{enlace}\n\nSi no creaste una cuenta, ignora este mensaje.";
        return (Asunto, html, texto);
    }

    public static (string Asunto, string Html, string Texto) CodigoVerificacion(string nombre, string codigo)
    {
        var asunto = $"{codigo} es tu código de verificación de Monitoreo e incidentes TI";
        var html = Marco(asunto, "Tu código vence en 10 minutos y sirve una sola vez.",
            Titulo("Tu código de verificación")
            + Parrafo($"Hola, {E(nombre)}:")
            + Parrafo("Este es tu código de verificación en dos pasos.")
            + Codigo(codigo, "Vence en 10 minutos · sirve una sola vez")
            + AvisoSeguridad("Si no intentaste ingresar, cambia tu contraseña: alguien la conoce. Nunca te pediremos este código por otro medio."),
            PieAutomatico);
        var texto = $"Hola, {nombre}:\n\nTu código de verificación de Monitoreo e incidentes TI es {codigo}. Vence en 10 minutos y sirve una sola vez.\n\nSi no intentaste ingresar, cambia tu contraseña.";
        return (asunto, html, texto);
    }

    public static (string Asunto, string Html, string Texto) RestablecerPassword(string nombre, string enlace)
    {
        const string Asunto = "Restablece tu contraseña de Monitoreo e incidentes TI";
        var html = Marco(Asunto, "El enlace para crear tu contraseña nueva vence en 1 hora.",
            Titulo("Restablece tu contraseña")
            + Parrafo($"Hola, {E(nombre)}:")
            + Parrafo("Recibimos una solicitud para restablecer tu contraseña. El enlace vence en 1 hora y sirve una sola vez.")
            + Boton("Restablecer contraseña", enlace)
            + Parrafo("Al guardar la contraseña nueva se cierran tus sesiones abiertas; tu verificación en dos pasos sigue activa.")
            + AvisoSeguridad("Si no lo solicitaste, ignora este mensaje: tu contraseña no cambia."),
            PieAutomatico);
        var texto = $"Hola, {nombre}:\n\nPara restablecer tu contraseña de Monitoreo e incidentes TI abre este enlace (vence en 1 hora y sirve una sola vez):\n{enlace}\n\nSi no lo solicitaste, ignora este mensaje.";
        return (Asunto, html, texto);
    }

    /// <summary>Aviso de incidente o excepción. Tono: critico | advertencia | ok | info (color de la franja y la insignia).</summary>
    public static (string Asunto, string Html, string Texto) Aviso(Notificaciones.ContenidoCorreo c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var (color, fondo, etiqueta) = c.Tono switch
        {
            "critico" => ("#C8231A", "#FDECEA", "Crítico"),
            "advertencia" => ("#9A6700", "#FFF4D6", "Advertencia"),
            "ok" => ("#1A7335", "#E6F4EA", "Resuelto"),
            _ => ("#006AA3", "#E5F2F9", "Información"),
        };
        var franja = c.Tono == "advertencia" ? "#FFBE00" : color;
        var filas = string.Concat(c.Filas.Select((f, i) => $"""
            <tr><td style="padding:10px 14px;{(i > 0 ? "border-top:1px solid #DDE3EC;" : "")}font-size:13px;color:#5F6B80;width:40%;vertical-align:top">{E(f.Etiqueta)}</td>
            <td style="padding:10px 14px;{(i > 0 ? "border-top:1px solid #DDE3EC;" : "")}font-size:13px;font-weight:600;color:#0B1F3A;text-align:right">{E(f.Valor)}</td></tr>
            """));
        var tabla = c.Filas.Count == 0 ? "" : $"""
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:4px 0 8px;border:1px solid #DDE3EC;border-radius:10px;border-collapse:separate">{filas}</table>
            """;
        var insignia = $"""<span style="display:inline-block;margin:0 0 10px;padding:3px 10px;border-radius:999px;font-size:12px;font-weight:700;color:{color};background:{fondo}">{etiqueta}</span>""";
        var html = Marco(c.Asunto, c.Titulo,
            insignia + Titulo(c.Titulo) + tabla + (c.Enlace is null ? "" : Boton(c.TextoEnlace ?? "Abrir en Monitoreo e incidentes TI", c.Enlace)),
            "Recibes este aviso por tu nivel en Monitoreo e incidentes TI. " + PieAutomatico, franja);
        var texto = $"{c.Titulo}\n\n{string.Join("\n", c.Filas.Select(f => $"{f.Etiqueta}: {f.Valor}"))}{(c.Enlace is null ? "" : $"\n\n{c.Enlace}")}";
        return (c.Asunto, html, texto);
    }
}
