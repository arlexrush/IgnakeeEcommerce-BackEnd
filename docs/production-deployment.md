# Despliegue de producción en Hetzner

## Componentes

El archivo `docker-compose.production.yml` ejecuta los siguientes contenedores:

- `gateway`: único punto de entrada HTTP público en el puerto configurado por `GATEWAY_PORT`.
- `api`: API interna, disponible únicamente desde la red de Compose.
- `worker`: procesa los eventos de RabbitMQ y expone salud solo en la red interna.
- `postgres` y `rabbitmq`: dependencias persistentes sin puertos publicados en el host.

pgAdmin no forma parte del despliegue de producción. Las tareas administrativas de PostgreSQL deben hacerse mediante acceso SSH restringido o una herramienta autorizada que se conecte desde la red privada.

## Preparación del host

1. Instalar Docker Engine con el complemento Docker Compose en la instancia de Hetzner.
2. Restringir el firewall del host a SSH administrativo y al puerto HTTPS del proxy TLS. No publicar puertos de PostgreSQL, RabbitMQ ni del worker.
3. Configurar un proxy TLS delante del gateway (por ejemplo, Caddy, Nginx o Hetzner Load Balancer) y reenviar los encabezados `X-Forwarded-For`, `X-Forwarded-Proto` y `X-Forwarded-Host`.
4. Copiar `.env.production.example` a `.env.production`, restringir sus permisos al usuario de despliegue y sustituir todos los valores `replace-with-*`.
5. Generar contraseñas distintas y de alta entropía para PostgreSQL, RabbitMQ, JWT, pgAdmin (si se usa fuera de este Compose), Stripe y proveedores externos. Nunca se versiona `.env.production`.

`ForwardedHeaders__KnownProxies` debe contener la IP del proxy TLS que se conectará a la API. No se deben aceptar esos encabezados desde clientes no confiables.

## Variables obligatorias

Además de las credenciales existentes de PostgreSQL y de la aplicación, producción requiere:

- `RABBITMQ_DEFAULT_USER` y `RABBITMQ_DEFAULT_PASS`: credenciales no predeterminadas del broker.
- `OTEL_EXPORTER_OTLP_ENDPOINT`: endpoint OTLP HTTPS del colector o del proveedor de observabilidad.
- `OTEL_EXPORTER_OTLP_HEADERS`: encabezados de autenticación del colector cuando sean necesarios. Debe tratarse como secreto.
- `Authentication__PublicBaseUrl`: URL HTTPS pública del gateway.
- `ForwardedHeaders__KnownProxies`: IP del proxy TLS de confianza.

Las aplicaciones solamente habilitan el exportador OTLP cuando está definido `OTEL_EXPORTER_OTLP_ENDPOINT`; la variable es obligatoria en producción para tener observabilidad centralizada.

## Despliegue y actualización

Desde la raíz del repositorio, tras actualizar la imagen o el código:

1. Revisar que `.env.production` contiene todos los secretos y no usa valores de ejemplo.
2. Construir y arrancar: `docker compose --env-file .env.production -f docker-compose.production.yml up -d --build`.
3. Consultar el estado: `docker compose --env-file .env.production -f docker-compose.production.yml ps`.
4. Verificar que todos los contenedores están `healthy` y revisar `docker compose --env-file .env.production -f docker-compose.production.yml logs --tail=200`.
5. Comprobar desde el proxy TLS el endpoint `GET /health/ready` del gateway.

La API y el worker aplican las migraciones de EF Core al iniciar. El despliegue debe realizarse con una copia de seguridad reciente de PostgreSQL y en una ventana compatible con posibles migraciones de esquema. Para revertir una versión, volver a desplegar la imagen anterior; no revertir una migración sin un plan específico para los datos.

## Salud y observabilidad

| Servicio | Liveness | Readiness | Criterio de readiness |
| --- | --- | --- | --- |
| Gateway | `/health/live` | `/health/ready` | Proceso HTTP disponible. |
| API | `/health/live` | `/health/ready` | PostgreSQL accesible. |
| Worker | `/health/live` | `/health/ready` | Los consumidores de pedidos y de comportamiento están conectados a RabbitMQ. |

Los tres procesos .NET escriben logs JSON estructurados por `stdout`, con `TraceId`, `SpanId` y `ParentId`. Cuando se configura OTLP, exportan logs, métricas y trazas con los nombres de servicio `ecommerce-api`, `ecommerce-gateway` y `ecommerce-messaging-worker`.

Alertar al menos ante un contenedor `unhealthy`, reinicios repetidos, endpoint de readiness no disponible, errores de PostgreSQL/RabbitMQ y aumento de respuestas HTTP 5xx. El colector de telemetría debe estar fuera de este Compose o ser un servicio gestionado, para mantener el despliegue de aplicación simple.

## Controles aplicados

- Solo el gateway publica un puerto del host; las dependencias se comunican por la red interna de Compose.
- API, gateway y worker se ejecutan como usuario no root, con filesystem de solo lectura, `/tmp` temporal, sin capacidades Linux adicionales y sin escalado de privilegios.
- Los contenedores tienen `healthcheck` y se inician respetando la disponibilidad de sus dependencias.
- Los secretos se inyectan desde `.env.production`, archivo ignorado por Git, nunca desde los archivos `appsettings` versionados.
