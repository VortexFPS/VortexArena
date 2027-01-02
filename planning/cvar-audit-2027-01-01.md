# Vortex Arena console variable audit

January 1, 2027 | Native game | [Console reference](../docs/reference/CVARS.md)

**Push speed already defaulted to 250.** Both [server registration](../src/VortexArena.Server/Cvars.cs) and the [physics fallback](../src/VortexArena.Common/Physics/PlayerSeparation.cs) agree. The console lost the description during registration and wrote an empty value on reset. The new tests cover search, completion, live edits, reset and the actual separation distance.

## Five movement settings absent at startup

The server sends [50 movement values](../src/VortexArena.Net/MoveVarsBlock.cs) to predicting clients. Five names were missing in the server store and the menu config pass. Their [movement defaults](../src/VortexArena.Common/Physics/MovementParameters.cs) still apply. The first two have active consumers.

| Name | Fallback | Effect today |
|---|---:|---|
| `sv_gameplayfix_nudgeoutofsolid` | 1 | Tries to free a player stuck inside solid geometry. |
| `sv_warsowbunny_airforwardaccel` | 1.00001 | Limits how quickly you gain forward speed in the air when Warsow-style acceleration is enabled. Stock physics disables that mode. |
| `sv_wallfriction` | 1 | The wall friction routine currently does nothing, matching upstream. |
| `sv_wallclip` | 0 | Sent to clients. Movement has no active consumer. |
| `sv_nostep` | 0 | Sent to clients. Movement has no active consumer. |

One other setting, `sv_slick_applygravity`, **exists** but [player physics](../src/VortexArena.Common/Physics/PlayerPhysics.cs) fixes the value at false. A console edit cannot enable it.

## Eight other missing names observed during the server probe

| Name | Meaning of absence |
|---|---|
| `g_dmlimit`, `g_duellimit` | Optional mode-specific score limits. Empty inherits `fraglimit`. Explicit zero means unlimited. Registering zero would change match rules. |
| `sv_public` | Deliberately absent for private hosting. The effective fallback is 0. Listing must remain opt-in. |
| `_endmatch`, `_isgraph` | Internal values defined in `commands.cfg` on the menu path. A private world skips this file. The resulting `sv_vote_command_restriction_votemode` was three characters (`1;;`) versus 181 through the menu. The private path loses the character lists. |
| `g_xonoticversion` | Upstream version placeholder from `xonotic-common.cfg`. Vortex supplies its own version and hostname. |
| `help_cfg_prefix` | Optional text formatting value defined by `help.cfg`. |
| `mapname` | The stand-alone world read this in CTS. The network host supplies it during setup in `NetGame.cs`. |

## Additional settings found by reading the code

These names were absent from both the deathmatch server and the menu config pass. They have real read sites. A specific mode, training tool or later client startup stage may supply them. This part of the audit did not exercise each feature.

| Area | Names and use |
|---|---|
| Server | `sv_adminnick` sets the displayed admin name. `g_playerstats_gametype` overrides the stats mode label. `sv_warpzone_trace` logs portal diagnostics. |
| Match rules | `g_invasion_rounds` sets the round cap. `g_race_respawn_delay` controls the delay before rejoining. `g_kick_teamkiller_severity` and `g_kick_teamkiller_bantime` control the penalty when team-kill enforcement is enabled. |
| Items and weapons | `g_start_items` sets starting item flags. `g_balance_blaster_primary_ammo` affects blaster ammo cost in the Vaporizer path. `g_debug_items_start_unavailable` forces selected pickups to start unavailable. |
| Overkill | `g_weapon_overkill_rpc_weaponstart`, `g_start_weapon_okrpc`, `g_weapon_overkill_hmg_weaponstart`, `g_start_weapon_okhmg` are two pairs of starting-weapon switches. Check aliases before exposing duplicate controls. |
| Bot movement | `bot_neural_corridor_frame`, `bot_neural_force_nocrouch` change the reference direction and crouching. |
| Bot training | `bot_neural_ctf_return_start_chance`, `bot_neural_ctf_hazard_start_chance`, `bot_neural_s11_hard_circuit_chance`, `bot_neural_s12_ramp` control training scenarios. Training overrides take priority. |
| Camera and aim | `cl_crosshair_trueaim_rate`, `cl_bob2smooth`, `cl_bob_limit`, `cl_bob_velocity_limit`, `cl_bobup`, `cl_rollspeed`, `chase_overhead`, `chase_pitchangle` tune aim traces and view motion. |
| Client and renderer | `cl_idle_warmup`, `cl_curl_maxspeed`, `r_world_megabatch`, `r_pvs_frustum_cull`, `r_dlight_tier_split`, `r_shadow_dlight_unshaded` affect warmup, downloads and drawing. Preserve automatic hardware selection where absence means automatic. |
| Compatibility | `cl_autopause` is an older switch for `sv_autopause`. `g_mapinfo_q3compat` and `sv_mapformat_is_quake3` have fallbacks for map handling. |

## What was checked

- Ran `python tools/find-cvars.py --json` over the native and compatibility source trees. The scan found 4,469 names and missed direct registration for 3,245. Config assignments, loop registrations and command names account for many matches. For example, `net_fakelag` is registered through a constant in `NetLagSimulator.cs`.
- Loaded the shipped configs with `ConfigLoader` and the engine help table in menu order. Separately booted `GameWorld` with shipped server configs, two simulated players, an empty collision world and 120 calls to `Frame(1/60)`. Compared `CvarService.UnregisteredReadNames` after movement capture across modes including Deathmatch, Duel and CTS. The 13 observed names are all listed above.
- Checked direct server command reads and writes, and the host console interpreter. No graphical client or external server was used. Maps, optional mutators, dynamically built names and settings registered later in the menu can change the list. Run `cvar_orphans` after using a feature to see missing reads in that console's store.

## Server descriptions recovered

These 132 names already had server defaults with descriptions. They lacked help after the shipped config and engine help pass before the fix. All 132 now have descriptions at that point. The list contains names only.

### Server (47)

`sv_allowlist`, `sv_allowlist_file`, `sv_anticheat_enforce_deterministic`, `sv_anticheat_telemetry`, `sv_anticheat_telemetry_notice`, `sv_antilag_viewtime_max`, `sv_autodemo`, `sv_catchup_wallbudget_ms`, `sv_cullentities_trace_lookahead_max`, `sv_cullentities_trace_players_only`, `sv_demo_bookmark`, `sv_intermission_cdtrack`, `sv_master_address_override`, `sv_master_catalog`, `sv_master_catalog_url`, `sv_master_url`, `sv_maxspectators`, `sv_overload_timedrop`, `sv_password`, `sv_player_softcollision`, `sv_player_softcollision_pushspeed`, `sv_predict_hits`, `sv_predict_kills`, `sv_predict_spread`, `sv_predict_weapons`, `sv_projectile_forward_max`, `sv_relay_address`, `sv_relay_buffer_mb`, `sv_relay_catchup`, `sv_relay_chat`, `sv_relay_chat_burst`, `sv_relay_chat_rate`, `sv_relay_delay`, `sv_relay_delay_min`, `sv_relay_dvr_seconds`, `sv_relay_dvr_viewers`, `sv_relay_key`, `sv_relay_listen_port`, `sv_relay_record`, `sv_relay_timeline_rate`, `sv_relay_uplink`, `sv_relay_upstream`, `sv_spawn_debug`, `sv_step_upspeed_max`, `sv_step_upspeed_scale`, `sv_vote_command_restriction_votemode`, `sv_vote_override_mostrecent`

### Gameplay (32)

`g_allow_checkpoints`, `g_balance_pause_health_regen`, `g_balance_pause_health_rot`, `g_balance_powerup_invincible_time`, `g_balance_powerup_invisibility_time`, `g_balance_powerup_speed_time`, `g_balance_powerup_strength_time`, `g_balance_selfdamagepercent`, `g_balance_superweapons_time`, `g_campaign`, `g_campaign_skill`, `g_leanplayer_acceleration`, `g_leanplayer_acceleration_fade`, `g_leanplayer_acceleration_max`, `g_leanplayer_damage`, `g_leanplayer_damage_fade`, `g_leanplayer_damage_max`, `g_maplist`, `g_monsters_edit`, `g_monsters_max`, `g_monsters_max_perplayer`, `g_physics_clientselect_options`, `g_pickup_fuel_jetpack`, `g_pickup_weapons_anyway`, `g_spawn_avoid_death_radius`, `g_spawn_avoid_death_time`, `g_spawn_avoid_los`, `g_spawn_avoid_los_distance`, `g_spawn_distance_enemies_only`, `g_spawn_furthest_topfraction`, `g_spawn_occupied_repick`, `g_start_delay`

### Bots (35)

`bot_directed_weapon_movement`, `bot_movement_skill`, `bot_neural`, `bot_neural_auto_reset`, `bot_neural_bake`, `bot_neural_climb_recovery`, `bot_neural_ctf_defender`, `bot_neural_ctf_live_role`, `bot_neural_expert_aim_ownership`, `bot_neural_failure_replay`, `bot_neural_fast_capture_reward`, `bot_neural_hazard_curriculum`, `bot_neural_hz`, `bot_neural_isolate_generated`, `bot_neural_map_cache`, `bot_neural_mw_hop_veto_speed`, `bot_neural_pro_strafe`, `bot_neural_ramp_jump_guard`, `bot_neural_real_map_speed_sup`, `bot_neural_safety_early_ticks`, `bot_neural_safety_progress_mask`, `bot_neural_safety_verifier`, `bot_neural_settle_guard`, `bot_neural_speed_drills`, `bot_neural_ticks_per_think`, `bot_neural_tracefan`, `bot_neural_train_supervision`, `bot_neural_traversal_gaze`, `bot_neural_traversal_shadow`, `bot_neural_w26_weapons`, `bot_neural_water_resolve`, `bot_neural_weights`, `bot_neural_world_reuse`, `bot_tactics`, `bot_weapon_skill`

### Other (18)

`_campaign_index`, `_campaign_name`, `_campaign_testrun`, `cl_connect_spectate`, `conductor_control`, `conductor_control_key`, `demo_bookmark_min_interval`, `demo_bookmark_notify`, `demo_bookmark_post`, `demo_bookmark_pre`, `demo_keyframe_interval`, `demo_seek_rebuild_window`, `demo_visual_seed`, `leadlimit`, `map_minplayers`, `password`, `serverflags`, `slowmo`
