# Checkout: idempotencia, reserva y outbox — diseño Fase 1

| Campo | Valor |
|---|---|
| Estado | Diseño aprobado e implementado en rama feat/checkout-idempotencia-reserva-outbox (PR contra develop); build/tests NOT_RUN en el entorno del agente, verificar en CI/revisión |
| INES | 0.7.0-review; perfiles baseline, dotnet, web-api, data, messaging, delivery |
| Contrato | ECOM-REQ-ERR y ECOM-REQ-AVAIL de los contratos Fase 1 aprobados 2026-12-23 |
| Línea base | develop a2835e6 (PR #28 fusionado) |

## Problema verificado en código

`CreateOrderCommandHandler` borra cualquier pedido Pending previo del comprador, crea pedido e intent de pago sin clave de idempotencia, sin reservar stock (`Product.Stock` existe pero checkout no lo descuenta ni lo reserva) y publica eventos de integración sin outbox transaccional. Un reintento puede duplicar pedido/intent; dos compradores pueden prometer el mismo stock; un fallo tras guardar puede perder el evento.

## Diseño propuesto

### 1. Idempotencia

- Cabecera `Idempotency-Key` obligatoria en crear pedido; el cliente genera una por intento de compra y la reutiliza en reintentos.
- Tabla `IdempotencyRecords`: clave, comprador, hash del payload, estado (InProgress/Completed/Failed), OrderId resultante, creada/expira.
- Índice único (comprador, clave). Misma clave + mismo hash: devuelve el pedido ya creado. Misma clave + hash distinto: 409.
- Retención 24 h; limpieza programada.

### 2. Reserva de stock

- Al crear pedido Pending: reservar por línea con actualización condicional atómica (`Stock >= cantidad`) dentro de la misma transacción; si alguna línea falla, rollback completo y error de disponibilidad con línea afectada.
- Reserva con caducidad alineada al intent de pago; al expirar o cancelar: liberar stock en transacción.
- Al confirmar pago: la reserva se convierte en descuento definitivo.
- Servicios/equipos: capacidad por fecha en fase posterior; este slice cubre bienes con stock.

### 3. Outbox

- Tabla `OutboxMessages`: tipo, payload, creada, publicada, intentos, error.
- `OrderCreated` se escribe en la misma transacción que el pedido; un dispatcher publica a RabbitMQ con reintentos y marca publicada solo tras confirmación.
- Consumidor idempotente por ID de mensaje.

## Migración y compatibilidad

- Migración EF aditiva: dos tablas nuevas, sin alterar columnas existentes.
- Clientes sin cabecera durante ventana de compatibilidad: se genera clave derivada de comprador+carrito y se registra aviso; después, 400.
- Rollback: desactivar por feature flag y revertir migración solo si no hay reservas activas.

## Pruebas de aceptación

1. Doble POST misma clave: un solo pedido, un solo intent.
2. Misma clave, payload distinto: 409.
3. Stock insuficiente en una línea: ningún descuento parcial.
4. Dos checkouts concurrentes por la última unidad: uno reserva, otro recibe error de disponibilidad.
5. Expiración de reserva libera stock.
6. Fallo del broker: el evento queda en outbox y se publica al recuperarse, sin duplicar efecto en consumidor.

## Decisiones que aprueba el propietario

- TTL de reserva: 20 minutos (decidido por Arlex el 2026-12-23); idempotencia: 24 horas.
- Ventana de compatibilidad sin cabecera.
- Pedido Pending previo: se reutiliza, no se borra ni se sustituye (decidido por Arlex el 2026-12-23); su reserva se renueva a 20 minutos al reanudar el pago.

## Implementación (2026-12-31)

- Puerto `ICheckoutStore` en Application; DbContext solo en Infrastructure (`CheckoutStore`, `OutboxDispatcher`, `CheckoutMaintenanceService`).
- Reclamo de idempotencia con índice único (comprador, clave); replay devuelve el pedido y reanuda el intent si faltaba; payload distinto o intento en curso: 409. Intento fallido: misma clave puede reintentar. Retención 24 h con limpieza programada.
- Reserva: descuento condicional atómico por línea dentro de la transacción del pedido; reutilizar el Pending libera su reserva anterior y renueva a 20 min sin doble descuento ni segundo evento. Expiración devuelve stock; pago confirmado convierte; pago fallido libera (solo en la transición del webhook).
- Outbox: `OrderCreated` en la misma transacción que el pedido nuevo; dispatcher publica con MessageId estable entre reintentos y marca publicado solo tras confirmación. El payload lleva `PaymentIntentId` nulo si el intent aún no existe (el intent se crea tras persistir, con clave de idempotencia en Stripe).
- Ventana de compatibilidad: sin cabecera se deriva clave de comprador+carrito y se registra aviso; retirar la ventana exige decisión y aviso a clientes, después 400.
- Núcleo común para ecommerce puro, Kynakee y RyanEat, sin lógica por contexto ni por superficie: los mismos contratos sirven a agente embebido, web y móvil responsive; cada implementación tendrá su propio frontend Blazor (directiva 2026-12-31, documento maestro v0.4 §8.6).
