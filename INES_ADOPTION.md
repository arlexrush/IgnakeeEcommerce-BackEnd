# INES Adoption — IgnakeeEcommerce-BackEnd

| Campo | Valor |
|---|---|
| Edición INES | 0.7.0-review (arlexrush/ignakee-dotnet-engineering-standard, master c859524) |
| Fecha de adopción | 2026-12-23 |
| Responsable | Arlex Guzman Aguilar (propietario); agentes IA como ejecutores supervisados |
| Estado | Adopción en curso sobre proyecto existente; línea base develop a83b610 / master 70e5c01 |
| Perfiles | baseline, agent, dotnet, web-api, data, messaging, ai, mcp-client, mcp-server, container, delivery |

## Estrategia de ramas (INES-PLN-007, INES-DEL-002-C001)

Estrategia seleccionada para este repositorio: **ramas de integración**.

- `master`: línea estable de releases.
- `develop`: integración.
- Ramas cortas por trabajo: `feature/*`, `fix/*`, `hotfix/*`, `refactor/*`, `chore/*`, `docs/*`, en minúsculas ASCII con guiones.
- Todo cambio: work item → rama → PR → commit → checks, trazable.
- Agentes: sin push directo a ramas protegidas, sin autoaprobación y sin fusionar ramas protegidas.
- Cada PR declara alcance, exclusiones, riesgos, compatibilidad y pruebas con estado PASS/FAIL/NOT_RUN/INCONCLUSIVE y evidencia.
- Promoción develop → master por PR con reglas de divergencia; sin cherry-picks silenciosos.

## Reglas de evidencia (INES-CNF-001)

- Sin evidencia suficiente: NOT_ASSESSED, nunca PASS.
- Una excepción válida nunca convierte FAIL en PASS; los controles críticos no admiten excepción.
- Test no ejecutado se informa NOT_RUN.

## Brechas conocidas al adoptar

| Brecha | Estado | Siguiente paso |
|---|---|---|
| Pedido anónimo, impuestos/direcciones/carrito sin propiedad | En remediación, PR #28 | Revisión y merge por propietario |
| Checkout sin idempotencia, reserva de stock ni outbox | NON_COMPLIANT | Slice Fase 1 con contrato aprobado |
| Sin CI verificable | NOT_ASSESSED | Fundación de ingeniería |
| Artefactos bin/obj versionados (205) | NON_COMPLIANT | Limpieza con .gitignore en PR propio |
| .NET 8 frente a objetivo .NET 10 | PARTIALLY_COMPLIANT | Modernización selectiva tras contratos |
| Supplier MCP: Bearer estático, fallback silencioso | PARTIALLY_COMPLIANT | Contrato v2 con scopes y frescura declarada |

## Alcance

Este documento gobierna este repositorio. Los contratos con Supplier MCP, Kynakee y frontend se coordinan según los contratos Fase 1 aprobados el 2026-12-23; ningún consumidor depende de DTO internos.
