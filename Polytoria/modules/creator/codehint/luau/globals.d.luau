declare json: {
    parse: ((string?) -> any),
    serialize: ((any?) -> string),
    null: (() -> string),
    isNull: ((string?) -> boolean),
}

declare guid: {
    new: (() -> string),
    empty: (() -> string),
}

declare _POLY_VERSION: string

declare _POLY_2: boolean

declare _LOCALTEST: boolean

declare function warn(message: string)

declare function wait(seconds: number?)

declare function spawn(callback: () -> ())

declare function tick(): number

declare function time(): number

declare function require(moduleScript: (ModuleScript)): any

declare function pcall(f: (...any) -> (boolean, any))

declare world: World

declare script: Script

declare Environment: Environment

declare Lighting: Lighting

declare Players: Players

declare ScriptService: ScriptService

declare Hidden: Hidden

declare ServerHidden: ServerHidden

declare PlayerDefaults: PlayerDefaults

declare PlayerGUI: PlayerGUI

declare Chat: ChatService

declare Filter: FilterService

declare Camera: Camera

declare Assets: AssetsService

declare Input: InputService

declare Achievements: AchievementsService

declare Tween: TweenService

declare class TweenService
	function Create(self: TweenService, instance: Instance, tweenInfo: TweenInfo, goals: { [string]: any }): Tween
	function GetValue(self: TweenService, alpha: number, easingStyle: EnumItem, easingDirection: EnumItem): number
	function SmoothDamp(self: TweenService, current: number | Vector2 | Vector3, target: number | Vector2 | Vector3, velocity: number | Vector2 | Vector3, smoothTime: number, maxSpeed: number?, dt: number?): (number | Vector2 | Vector3, number | Vector2 | Vector3)
end

declare class TweenInfo
	Time: number
	EasingStyle: EnumItem
	EasingDirection: EnumItem
	RepeatCount: number
	Reverses: boolean
	DelayTime: number
	function new(time: number?, easingStyle: EnumItem?, easingDirection: EnumItem?, repeatCount: number?, reverses: boolean?, delayTime: number?): TweenInfo
end

declare class Tween
	function Play(self: Tween)
	function Pause(self: Tween)
	function Cancel(self: Tween)
	Instance: Instance
	TweenInfo: TweenInfo
	PlaybackState: EnumItem
	Completed: PTSignal
end

declare CoreUI: CoreUIService

declare Stats: Stats

declare Teams: Teams

--- Server only. Calls from a client script fail at runtime. Read and write player data through a server script, and validate any client request on the server.
declare Datastore: DatastoreService

--- Server only. HTTP requests from client scripts are rejected. Keep credentials and request decisions on the server; use a NetworkEvent for client requests and validate them server-side.
declare Http: HttpService

declare Insert: InsertService

--- Purchase ownership and receipt operations are server-authoritative. Do not trust a client script to grant items or confirm ownership; validate and grant on the server.
declare Purchases: PurchasesService

--- Server-authoritative achievement award/check APIs. Do not award achievements from client scripts; request the action and validate it on the server.
declare Achievements: AchievementsService

--- World creation and teleport operations are server-only. A client script cannot safely choose or authorize its own destination.
declare Worlds: WorldsService

declare Capture: CaptureService

declare Presence: PresenceService

declare Creator: CreatorService

declare CreatorContext: CreatorContextService

declare IO: IOService

declare Addons: CreatorAddons

declare Selections: CreatorSelections

declare History: CreatorHistory

declare CreatorGUI: CreatorGUI

declare Preferences: PreferencesService

declare Hooks: HookService
