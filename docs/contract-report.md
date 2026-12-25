# Отчёт сверки контракта IPC v1

- Ядро: `C:\Users\Egor Egorov\bypass-manager-deepseek`
- SHA: `466daefac130ab894c46b5b76b9005a8f30dfb9e`
- api_version: 1
- Методов в реестре: 79; в каталоге приложения: 79
- Расхождений: 0

| Метод | Сервис | Каналы | Capability | Обязательные параметры | Маскирование | Ошибки |
|---|---|---|---|---|---|---|
| `catalog.update` | core | commands | catalog | expected_config_rev, operation_id, source | source | STALE_REVISION, OPERATION_CONFLICT, BUSY, INVALID_PARAMS, VERIFY_FAILED, UPDATE_IN_PROGRESS |
| `checks.run` | core | commands | checks | operation_id | — | BUSY, OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `connection.nodes` | core | commands | connection.read | — | — |  |
| `connection.restart` | core | commands | connection.control | expected_config_rev, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED, FEATURE_UNAVAILABLE, OUTCOME_UNKNOWN |
| `connection.select` | core | commands | connection.select | catalog_rev, expected_config_rev, node_id, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED, INVALID_REQUEST |
| `connection.start` | core | commands | connection.control | expected_config_rev, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED, FEATURE_UNAVAILABLE, OUTCOME_UNKNOWN |
| `connection.stop` | core | commands | connection.control | expected_config_rev, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED, FEATURE_UNAVAILABLE |
| `connections.list` | core | commands | routing | — | target |  |
| `core.abort_update` | core | commands | update | transaction_id | — | UPDATE_IN_PROGRESS, PERMISSION_DENIED |
| `core.commit_update` | core | commands | update | transaction_id | — | UPDATE_IN_PROGRESS, PERMISSION_DENIED |
| `core.health` | core | commands | — | — | — |  |
| `core.hello` | core | commands, events | — | api_versions, channel, client, client_version, required | — | API_INCOMPATIBLE |
| `core.prepare_update` | core | commands | update | transaction_id | — | UPDATE_IN_PROGRESS, BUSY, PERMISSION_DENIED |
| `droute.install` | core | commands | droute | operation_id | — | OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `droute.uninstall` | core | commands | droute | operation_id | — | OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `events.subscribe` | core | events | events | after_seq, instance_id | — | RESYNC_REQUIRED, API_INCOMPATIBLE |
| `guard.arm` | core | commands | connection.control | instance_id, operation_id | — | BUSY, STALE_REVISION, PERMISSION_DENIED, OPERATION_CONFLICT, OUTCOME_UNKNOWN, FEATURE_UNAVAILABLE |
| `health.get` | core | commands | health | — | — |  |
| `health.run` | core | commands | health | operation_id | — | BUSY, OPERATION_CONFLICT |
| `jobs.cancel` | core | commands | jobs | job_id, operation_id | — | BUSY, OPERATION_CONFLICT |
| `jobs.get` | core | commands | jobs | job_id | — |  |
| `jobs.list` | core | commands | jobs | — | — |  |
| `migration.tray.apply` | core | commands | migration | expected_config_rev, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, OUTCOME_UNKNOWN, FEATURE_UNAVAILABLE |
| `migration.tray.plan` | core | commands | migration | — | — | FEATURE_UNAVAILABLE |
| `modules.credentials.get` | core | commands | modules | module_id | connection | PERMISSION_DENIED, FEATURE_UNAVAILABLE, INVALID_PARAMS |
| `modules.disable` | core | commands | modules | module_id, operation_id | — | BUSY, STALE_REVISION, OPERATION_CONFLICT |
| `modules.enable` | core | commands | modules | module_id, operation_id | — | BUSY, STALE_REVISION, OPERATION_CONFLICT |
| `modules.get` | core | commands | modules | module_id | — |  |
| `modules.list` | core | commands | modules | — | — |  |
| `modules.plan` | core | commands | modules | — | — |  |
| `modules.profiles.list` | core | commands | modules | module_id | — | FEATURE_UNAVAILABLE, INVALID_PARAMS |
| `modules.profiles.select` | core | commands | modules | module_id, operation_id, profile_id | — | FEATURE_UNAVAILABLE, INVALID_PARAMS, STALE_REVISION, OPERATION_CONFLICT |
| `modules.profiles.validate` | core | commands | modules | module_id, profile_id | — | FEATURE_UNAVAILABLE, INVALID_PARAMS |
| `modules.runtime.restart` | core | commands | modules | module_id, operation_id | — | BUSY, FEATURE_UNAVAILABLE, VERIFY_FAILED, OPERATION_CONFLICT, OUTCOME_UNKNOWN, PERMISSION_DENIED |
| `modules.runtime.start` | core | commands | modules | module_id, operation_id | — | BUSY, FEATURE_UNAVAILABLE, VERIFY_FAILED, OPERATION_CONFLICT, OUTCOME_UNKNOWN, PERMISSION_DENIED |
| `modules.runtime.status` | core | commands | modules | — | — |  |
| `modules.runtime.stop` | core | commands | modules | module_id, operation_id | — | BUSY, FEATURE_UNAVAILABLE, VERIFY_FAILED, OPERATION_CONFLICT |
| `modules.settings.get` | core | commands | modules | module_id | secret | INVALID_PARAMS |
| `modules.settings.update` | core | commands | modules | module_id, operation_id, patch | patch | FEATURE_UNAVAILABLE, INVALID_PARAMS, STALE_REVISION, OPERATION_CONFLICT |
| `networks.list` | core | commands | networks | — | — |  |
| `operations.get` | core | commands | — | operation_id | params |  |
| `panic.disable_all` | core | commands | panic | operation_id | — | BUSY, OPERATION_CONFLICT, PERMISSION_DENIED, FEATURE_UNAVAILABLE |
| `panic.resume` | core | commands | panic | operation_id | — | BUSY, OPERATION_CONFLICT, OUTCOME_UNKNOWN |
| `profiles.apply` | core | commands | profiles | expected_config_rev, operation_id, profile_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY |
| `profiles.list` | core | commands | profiles | — | — |  |
| `quality.history` | core | commands | routing | — | host |  |
| `quality.nodes` | core | commands | routing | — | host |  |
| `quality.test` | core | commands | routing | action, operation_id | target |  |
| `reachability.explain` | core | commands | routing | host, port, transport | — |  |
| `reachability.reset` | core | commands | routing | operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED |
| `reachability.status` | core | commands | routing | — | — |  |
| `routes.apply` | core | commands | routes | expected_config_rev, operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, OUTCOME_UNKNOWN |
| `routes.audit` | core | commands | routes | operation_id | — | BUSY, OPERATION_CONFLICT |
| `routes.list` | core | commands | routes | — | — |  |
| `routes.rollback` | core | commands | routes | operation_id | — | STALE_REVISION, OPERATION_CONFLICT, BUSY, OUTCOME_UNKNOWN |
| `routing.respond` | core | commands | routing | action, operation_id | patch | STALE_REVISION, OPERATION_CONFLICT, BUSY |
| `routing.state` | core | commands | routing | — | — |  |
| `service_catalog.import` | core | commands | routing | operation_id | package | VERIFY_FAILED, STALE_REVISION, OPERATION_CONFLICT, INVALID_PARAMS, BUSY |
| `settings.get` | core | commands | settings | — | secret |  |
| `settings.patch` | core | commands | settings | expected_config_rev, operation_id, patch | patch | STALE_REVISION, OPERATION_CONFLICT, BUSY, PERMISSION_DENIED |
| `state.get` | core | commands | state.read | — | — |  |
| `system.elevated` | core | commands | — | name, operation | — | FEATURE_UNAVAILABLE, PERMISSION_DENIED, INTERNAL_ERROR, OUTCOME_UNKNOWN |
| `tgws.restart` | core | commands | tgws | operation_id | — | OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `transfer.analyze` | core | commands | transfer | path | content | INVALID_PARAMS, VERIFY_FAILED, PERMISSION_DENIED |
| `transfer.export` | core | commands | transfer | expected_config_rev, operation_id, path | content | STALE_REVISION, OPERATION_CONFLICT, BUSY, INVALID_PARAMS, VERIFY_FAILED, UPDATE_IN_PROGRESS |
| `transfer.import` | core | commands | transfer | expected_config_rev, operation_id, path | content | STALE_REVISION, OPERATION_CONFLICT, BUSY, INVALID_PARAMS, VERIFY_FAILED, UPDATE_IN_PROGRESS |
| `transfer.restore` | core | commands | transfer | expected_config_rev, import_id, operation_id | content | STALE_REVISION, OPERATION_CONFLICT, BUSY, INVALID_PARAMS, VERIFY_FAILED, UPDATE_IN_PROGRESS |
| `updater.check` | updater | commands | — | — | — |  |
| `updater.hello` | updater | commands, events | — | api_versions, channel, client, client_version, required | — | API_INCOMPATIBLE |
| `updater.install` | updater | commands | — | candidate_dir, expected_active_version, kit_dir, operation_id, release_id | — | VERIFY_FAILED, UPDATE_IN_PROGRESS, BUSY, DATA_INCOMPATIBLE, OPERATION_CONFLICT |
| `updater.modules.apply` | updater | commands | — | kit_dir, module_id, operation_id | — | VERIFY_FAILED, UPDATE_IN_PROGRESS, BUSY, OPERATION_CONFLICT |
| `updater.modules.rollback` | updater | commands | — | module_id, operation_id | — | VERIFY_FAILED, UPDATE_IN_PROGRESS, BUSY, OPERATION_CONFLICT |
| `updater.policy.get` | updater | commands | — | — | — |  |
| `updater.policy.set` | updater | commands | — | policy | — | PERMISSION_DENIED |
| `updater.rollback` | updater | commands | — | kit_dir, operation_id | — | VERIFY_FAILED, UPDATE_IN_PROGRESS, BUSY, OPERATION_CONFLICT |
| `updater.status` | updater | commands | — | — | — |  |
| `zapret.restart` | core | commands | zapret | operation_id | — | OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `zapret.set_strategy` | core | commands | zapret | name, operation_id | — | OPERATION_CONFLICT, FEATURE_UNAVAILABLE |
| `zapret.sweep` | core | commands | zapret | operation_id | — | BUSY, OPERATION_CONFLICT, FEATURE_UNAVAILABLE |

