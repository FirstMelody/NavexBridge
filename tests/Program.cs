using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using NavexBridge;

if (args.Length < 2) throw new ArgumentException("Expected paths to unpacked Navex and Dalamud directories");
var navDir = Path.GetFullPath(args[0]);
var dalamudDir = Path.GetFullPath(args[1]);
AssemblyLoadContext.Default.Resolving += (alc, name) =>
{
    var path = Path.Combine(dalamudDir, name.Name + ".dll");
    return File.Exists(path) ? alc.LoadFromAssemblyPath(path) : null;
};
var context = new AssemblyLoadContext("NavexBridge.Integration", isCollectible: true);
context.Resolving += (alc, name) =>
{
    foreach (var dir in new[] { navDir, dalamudDir })
    {
        var file = Path.Combine(dir, name.Name + ".dll");
        if (File.Exists(file)) return alc.LoadFromAssemblyPath(file);
    }
    return null;
};
var nav = context.LoadFromAssemblyPath(Path.Combine(navDir, "Navex.dll"));
var core = context.LoadFromAssemblyName(new("Navex.Core"));
var surface = core.Require("Navex.Core.Data.GroundNavData").GetProperty("Surface") != null;
var dalamud = context.LoadFromAssemblyName(new("Dalamud"));
int passed = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
    passed++;
}
object data = null!;
void Publish(object?[] a)
{
    var m = data.GetType().GetMethod("Publish")!;
    m.Invoke(data,m.GetParameters().Length == 2 ? [..a,null] : a);
}
object New(Type type, params object?[] a) => Activator.CreateInstance(type, a)!;
// Fixtures name only what they care about, so unrelated constructor changes in Navex do not break them.
object Named(Type type, params (string Name, object? Value)[] values) => Fixture.Build(type,
    p => values.FirstOrDefault(v => v.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Value);
object Wire(Type type, params object?[] services) => Fixture.Wire(type, services);
Type Runtime(string type) => nav.Require("Navex.Runtime." + type);
bool HasField(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) != null;

Check(HasField(dalamud.Require("Dalamud.Plugin.ExposedPlugin"), "<plugin>P") &&
      HasField(dalamud.Require("Dalamud.Plugin.Internal.Types.LocalPlugin"), "instance") &&
      HasField(nav.Require("Navex.Plugin"), "serviceProvider"), "plugin discovery fields");
var unified = Runtime("NavigationService").GetMethod("PlanGroundAsync") == null;
foreach (var prop in new[]{"IsRunning","Waypoints","CurrentPlanID","MovementAllowed"})
    Check(Runtime("NavigationMoveExecutor").Property(prop).CanRead, "executor." + prop);
var controlType = nav.Require("Navex.Game.GameControlService");
foreach (var name in new[]{"IsDiving","IsFlying"})
    Check(unified ? controlType.Method(name).ReturnType == typeof(bool)
                  : Runtime("NavigationMoveExecutor").Property(name).PropertyType == typeof(bool), "player state " + name);
Check(nav.Require("Navex.Game.GameWorldState").Property("ReferencePosition").PropertyType == typeof(Vector3), "player position binding");
var marker = nav.Require("Navex.Game.GameWorldState").GetMethod("TryGetFlagMarker")!.GetParameters()[0];
Check(marker.IsOut && marker.ParameterType.GetElementType()!.Property("Position").PropertyType == typeof(Vector2),
    "world flag position");
Check(marker.ParameterType.GetElementType()!.Property("TerritoryID").PropertyType ==
    nav.Require("Navex.Game.GameWorldState").Property("CurrentTerritoryID").PropertyType, "flag and territory IDs agree");
var configType = nav.Require("Navex.Hosting.PluginConfigStore");
foreach (var property in new[]{"AutoLoadNavmesh","EnableDTR"})
    Check(configType.Property("Current").PropertyType.Property(property) is { CanRead: true, CanWrite: true } p &&
          p.PropertyType == typeof(bool), property + " setting");
Check(configType.Method("Save").ReturnType == typeof(void) &&
    nav.Require("Navex.UI.Windows.MainWindow").Property("IsOpen") is { CanRead: true, CanWrite: true }, "save and window bindings");

// Upstream changes that must not matter, and those that must be named while binding.
var extended = new RecordShape(typeof(ExtendedStep),["Action","Start"],"Tolerance");
var original = new ExtendedStep("Walk",Vector3.One,7,"kept");
Check(!extended.Has("Tolerance") && extended.Create(("Start",Vector3.One),("Tolerance",2f),("Action","Fly")) is
    ExtendedStep { Action: "Fly", LinkID: 3, Note: null }, "removed optional and added defaulted members need no update");
Check(extended.Copy(original,("Action","Land")).Equals(original with { Action = "Land" }), "copies keep unknown members");
string Failure(Action bind)
{
    try { bind(); return ""; }
    catch (Exception ex) when (ex is MissingMemberException or TypeLoadException) { return ex.Message; }
}
Check(Failure(() => _ = new RecordShape(typeof(ExtendedStep),["Action","Start","End"])).Contains("no longer has End"),
    "a removed required member fails while binding");
Check(Failure(() => _ = new RecordShape(typeof(ExtendedStep),["Action"])).Contains("now requires Start"),
    "a new mandatory member fails while binding");
Check(core.Require("Navex.Old.Place.NavigationPath").FullName!.EndsWith(".NavigationPath") &&
    Failure(() => core.Require("Navex.Core.Plan.Missing")).Contains("Missing not found"), "types are found after a namespace move");

// Three stacked walkable surfaces, with the top one marked unreachable.
var geometry = new GroundFixtures(core, surface ? null : context.LoadFromAssemblyName(new("DotRecast.Detour")));
var mesh = geometry.Stacked();
Check(mesh.GetType().Name == (surface ? "GroundSurfaceWorld" : "DtNavMesh"),
    surface ? "real Navex ground surface" : "real DotRecast mesh");
var geometryName = surface ? "surface" : "mesh";
data = New(Runtime("NavDataStore"));
var terrain = Named(core.Require("Navex.Core.Data.GroundNavData"),(geometryName,mesh));
var links = core.Require("Navex.Core.Data.LogicalLinkSet").GetProperty("Empty")!.GetValue(null);
// An open flight region with a real graph for avoidance queries.
var volume = New(core.Require("Navex.Core.Data.Flight.FlightVolume"),Vector3.Zero,1f,1f,
    1,1,1,new int[1],Array.Empty<int>(),Array.Empty<ulong>());
var buildGraph = core.Require("Navex.Core.Build.Flight.FlightGraphBuilder").GetMethod("Build")!;
var graph = buildGraph.Invoke(null,buildGraph.GetParameters().Select(p =>
    p.ParameterType.IsInstanceOfType(volume) ? volume : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None :
    p.HasDefaultValue && p.DefaultValue is not null ? p.DefaultValue : p.ParameterType == typeof(int) ? 1 : (object?)null).ToArray());
var airspace = Named(core.Require("Navex.Core.Data.FlightNavData"),("volume",volume),("graph",graph));
var snapshot = New(core.Require("Navex.Core.Data.NavData"),"test",terrain,airspace,links);
Publish([snapshot]);
using var store = (IDisposable)New(Runtime("NavigationPlanStore"),data);
var planner = New(core.Require("Navex.Core.Query.Ground.GroundPlanner"));
object? Instance(string name) => core.Require("Navex.Core.Query." + name) is { IsAbstract: false } t ? New(t) : null;
var flightPlanner = Instance("Flight.FlightPlanner");
var groundQuery = Instance("Ground.GroundSpatialQuery");
var flightQuery = Instance("Flight.FlightSpatialQuery");
var hybridPlanner = Wire(core.Require("Navex.Core.Query.Hybrid.HybridPlanner"),planner,flightPlanner,groundQuery,flightQuery);
// Navex logs a query canceled while its worker runs, so the service needs a logger.
object quietLog;
using (context.EnterContextualReflection())
    quietLog = DispatchProxy.Create(dalamud.Require("Dalamud.Plugin.Services.IPluginLog"),typeof(Proxy));
((Proxy)quietLog).Handler = (_,_) => null;
using var service = (IDisposable)Wire(Runtime("NavigationService"),data,planner,flightPlanner,hybridPlanner,groundQuery,flightQuery,quietLog);
var start = new Vector3(2,1,2);
var end = new Vector3(7,1,7);
var player = new Player { ReferencePosition = start };
var exec = new Executor();
bool Begin(ulong id)
{
    object?[] a = [id,null];
    if (!(bool)store.GetType().GetMethod("TryBeginExecution")!.Invoke(store,a)!) return false;
    exec.CurrentPlanID = id;
    exec.Path = a[1];
    exec.StepIndex = 0;
    exec.IsRunning = true;
    exec.Waypoints = [.. new PathCodec(store).Export(exec.Path!)];
    return true;
}
void Stop()
{
    exec.IsRunning = false;
    exec.CurrentPlanID = 0;
}
HashSet<Type> registrations;
using (context.EnterContextualReflection()) registrations = Fixture.Registrations(nav);
Check(new[] { data.GetType(), service.GetType(), store.GetType(), Runtime("NavigationMoveExecutor"),
    nav.Require("Navex.Game.GameWorldState"), controlType, configType, nav.Require("Navex.UI.Windows.MainWindow") }
    .All(registrations.Contains), "all NavexRuntime services are registered by Navex");
object? Resolve(Type type)
{
    if (!registrations.Contains(type)) return null;
    return new[] { planner, flightPlanner, hybridPlanner }.SingleOrDefault(type.IsInstanceOfType) ??
        (type.Name is "GameControlService" or "GameWorldState" ? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type) : null);
}
var control = new GameControl(exec);
var backend = new NavexRuntime(data,service,store,exec,player,control,Begin,Stop,Resolve)
{
    Controls = new(new ConfigStore(), new MainWindow(), new FlagWorld())
};
Check(backend.GroundBackend == (surface ? "Surface" : "Mesh"), "binding reports the active ground backend");
Check(backend.Mode(end,false) == 1 && backend.Mode(end,true) == 2, "Move.To ground and flight modes");
using (context.EnterContextualReflection())
    IpcChecks.Run(Check,nav,dalamud,data,service,store,backend,exec);
MtrChecks.Run(Check, data, service, store, exec, player, control, Begin, Stop, Resolve);
if (args.Length > 2) MtrChecks.CheckGameFiles(Check, args[2]);
Check(backend.Floor(new(5,5.9f,5),true,0.2f)?.Y == 1, "floor below, ignoring closer overhead surface");
Check(backend.Floor(new(5,6,5),true,0.2f)?.Y == 6, "exact floor");
Check(backend.Floor(new(5,1024,5),true,0.2f)?.Y == 11, "highest floor");
Check(backend.Floor(new(5,1024,5),false,0.2f)?.Y == 6, "unreachable filtered");
Check(backend.Floor(new(5,0,5),true,0.2f) == null && backend.Floor(new(100,10,5),true,0.2f) == null, "no floor");
var log = new List<string>();
long now = 0;
var session = new NavigationSession(backend,log.Add,() => now);
List<Vector3> Finish(Task<List<Vector3>> task)
{
    if (!SpinWait.SpinUntil(() => { session.Tick(); return task.IsCompleted; },5000)) throw new TimeoutException();
    return task.GetAwaiter().GetResult();
}
using var cts = new CancellationTokenSource();
var path = Finish(session.Plan(start,end,false,cts.Token));
Check(path.Count >= 2 && path[0] == start && Vector3.Distance(path[^1],end)<0.01f, "Navex planning and Questionable start");
session.Stop();
session.Move([..path.Skip(1)],false);
cts.Cancel();
session.Tick();
Check(log.Last().Contains("native") && session.Running && session.Remaining.SequenceEqual(path.Skip(1).SkipLast(1)),
    "Stop / Move / late cancel keeps native steps without executing the IPC goal twice");
session.Stop();
Check(!session.Running && session.Remaining.Count == 0, "stop and remaining points");
// The requested point is above the synthetic mesh. Its projection, not the raw request,
// must survive dropping the IPC goal and be the only final step on a full round trip.
var projected = Finish(session.Plan(start, end + Vector3.UnitY, false, default));
Check(projected.Count >= 3 && projected[^2] == end && projected[^1] == end,
    "ground query retains the resolved endpoint when the request is off the mesh");
session.Move(projected,false);
Check(log.Last().Contains("native") && session.Remaining.SequenceEqual([end]),
    "untrimmed IPC path reuses the native route without a second final step");
session.Stop();
// Ul'dah, quest 3223 sequence 1. Replay Navex's actual partial corridor into the real plan store.
var codec = new PathCodec(store);
var spawn = new Vector3(-119.127075f,2,-139.29877f);
var crystal = new Vector3(-144.51825f,-1.3580933f,-169.6651f);
List<Vector3> corridor = [new(-120,2.0999756f,-140.6f),new(-128,-1.8999634f,-152.6f),
    new(-140.2f,-3.0999756f,-171.2f),new(-142,-3.0999756f,-173.4f),new(-143.2f,-3.0999756f,-173.6f),
    new(-147,-3.2000122f,-174.2f),new(-147.1f,-2.899994f,-173.7f)];
object PartialPath(Vector3 from, List<Vector3> points, Vector3 destination, bool flight = false)
{
    var template = codec.Import(from, points, flight, false, 0.25f);
    var type = template.GetType();
    return New(type, Enum.Parse(type.Property("Status").PropertyType, "Partial"),
        type.Property("RequestedMode").GetValue(template), destination, points[^1], 0f,
        type.Property("Steps").GetValue(template));
}
object Partial(Vector3 destination, bool flight = false) => PartialPath(spawn, corridor, destination, flight);
var segment = codec.Decode(Partial(crystal), spawn);
Check(segment.Ends.SequenceEqual(corridor) && Vector3.Distance(segment.Ends[^1], crystal) < 10.9f,
    "aetheryte partial keeps reachable steps only");
Check(backend.Execute(segment, corridor, false, 0.25f, backend.Epoch()) != 0 &&
    exec.Waypoints.SequenceEqual(corridor) &&
    (Vector3)exec.Path!.GetType().Property("RequestedDestination").GetValue(exec.Path)! == corridor[^1],
    "partial segment executes through native store without targeting obstacle");
Stop();
Check(codec.Decode(Partial(crystal), null).Ends.Length == 0, "partial fallback disabled for strict queries");
Check(codec.Decode(Partial(crystal,true), spawn).Ends.Length == 0, "reject partial flight");
Check(codec.Decode(Partial(crystal), corridor[^1]).Ends.Length == 0, "reject stationary partial");
Check(codec.Decode(Partial(crystal), crystal).Ends.Length == 0, "reject regressive partial");
Check(codec.Decode(Partial(corridor[^1] - new Vector3(25,0,0)), spawn).Ends.SequenceEqual(corridor),
    "usable partial has no fixed horizontal cutoff");
Check(codec.Decode(Partial(corridor[^1] - new Vector3(0,15,0)), spawn).Ends.SequenceEqual(corridor),
    "usable partial has no fixed height cutoff");

// Quest 680, Gridania. The reported eight steps end 5.014m from the NPC.
// The bridge must preserve the segment even if no better route can be found.
var plaza = new Vector3(32.48508f, 1.2f, 38.59702f);
var officer = new Vector3(-69.5354f, -0.50095016f, -9.99469f);
var stop = new Vector3(-69.1f, -0.5f, -4.999996f);
var gridania = Enumerable.Range(1, 8).Select(i => Vector3.Lerp(plaza, stop, i / 8f)).ToList();
var fallback = codec.Decode(PartialPath(plaza, gridania, officer), plaza);
Check(fallback.IsPartial && fallback.Ends.SequenceEqual(gridania), "quest 680 preserves the reported endpoint");
Check(codec.Decode(PartialPath(plaza, gridania, officer), null).Ends.Length == 0,
    "explicit constraints still require a successful plan");

// Quest 677, Bentbranch Meadows. Only the start, destination, last point and count
// were logged. The intermediate steps are synthetic and must survive decoding unchanged.
var approach = new Vector3(44.39806f, -11.720445f, 154.1723f);
var bentbranch = new Vector3(13.076904f, 0.56451416f, 35.90442f);
var reachable = new Vector3(13.3f, -1.1499939f, 44.300003f);
var steps = Enumerable.Range(1, 18).Select(i => Vector3.Lerp(approach, reachable, i / 18f)).ToList();
var reported = PartialPath(approach, steps, bentbranch);
var accepted = codec.Decode(reported, approach);
Check(accepted.IsPartial && accepted.Ends.SequenceEqual(steps) && accepted.Ends[^1] == reachable,
    "Bentbranch accepts all 18 steps without an aetheryte lookup");
Check(backend.Execute(accepted, steps, false, 0.25f, backend.Epoch()) != 0 &&
      exec.Waypoints.SequenceEqual(steps) &&
      (Vector3)exec.Path!.GetType().Property("RequestedDestination").GetValue(exec.Path)! == reachable,
    "native execution stops at the last step without entering the crystal");
Stop();

var hoverPoint = end + Vector3.UnitY * 2.6f;
var edited = Finish(session.Plan(start,end,false,default)).Skip(1).ToList();
edited.Insert(0,new(2,1,6));
session.Tolerance = 0.4f;
session.Move(edited,false);
Check(log.Last().Contains("external") && session.Remaining.SequenceEqual(edited), "modified path kept exactly");
object[] ActiveSteps() => ((System.Collections.IEnumerable)exec.Path!.GetType().Property("Steps").GetValue(exec.Path)!).Cast<object>().ToArray();
object FirstStep() => ActiveSteps()[0];
string[] Actions() => ActiveSteps().Select(s => s.GetType().Property("Action").GetValue(s)!.ToString()!).ToArray();
object Prop(string name) => FirstStep().GetType().Property(name).GetValue(FirstStep())!;
// Navex 1.0.6 and earlier read the radius from the step. The bridge applies it for later versions.
float? Radius(object step) => step.GetType().GetProperty("Tolerance")?.GetValue(step) as float?;
bool stepRadius = codec.HasStepTolerance;
Check(Radius(FirstStep()) == (stepRadius ? 0.4f : null) && Prop("Action").ToString() == "Walk", "external tolerance");
session.Tolerance = 2f;
Check(Radius(FirstStep()) == (stepRadius ? 2f : null), "live tolerance change for AutoDuty final waypoint");
session.Tolerance = 0.4f;
// True once the bridge itself ends the current route with the player at the given point.
bool Arrives(Vector3 at)
{
    var (id, before) = (exec.CurrentPlanID, player.ReferencePosition);
    player.ReferencePosition = at;
    session.Tick();
    player.ReferencePosition = before;
    if (session.Running) return false;
    // Navex ends the plan as canceled when it stops. The recorded arrival must win.
    var finish = store.GetType().GetMethod("CompleteExecution")!;
    finish.Invoke(store,[id,Enum.Parse(finish.GetParameters()[1].ParameterType,"Canceled")]);
    return backend.PlanState(id) == "Arrived" ? true : throw new Exception("arrival recorded as " + backend.PlanState(id));
}
Check(!Arrives(edited[0]) && !Arrives(end), "earlier waypoints are left to Navex");
(exec.Waypoints, exec.StepIndex) = ([end], edited.Count - 1);
Check(!Arrives(end + new Vector3(0.45f,0,0)) && !Arrives(end + new Vector3(0,2,0)),
    "outside the tolerance or on another floor is no arrival");
session.MovementAllowed = false;
Check(!Arrives(end), "no arrival while paused");
session.MovementAllowed = true;
exec.IsFlying = true;
Check(!Arrives(end), "no ground arrival while airborne");
exec.IsFlying = false;
Check(Arrives(end + new Vector3(0.35f,0.3f,0)) != stepRadius, "follow tolerance ends the route exactly when Navex cannot");
session.Move([hoverPoint],true);
Check(!Arrives(hoverPoint + new Vector3(0,0.45f,0)) && Arrives(hoverPoint + new Vector3(0,0.35f,0)) != stepRadius,
    "flight tolerance is measured in three dimensions");
session.Move([end],true);
Check(Actions().SequenceEqual(["Fly","Land"]), "direct flight to ground includes landing");
(exec.Waypoints, exec.StepIndex) = ([end], 1);
Check(!Arrives(end), "landing is never cut short by the follow tolerance");
exec.IsDiving = true;
session.Move([end],true);
Check(Actions().SequenceEqual(["DiveMove"]),"direct dive");
exec.IsDiving = false;
session.Stop();
var airborne = new Vector3(20,15,7);
player.ReferencePosition = airborne;
exec.IsFlying = true;
var arriving = Finish(session.Plan(airborne + Vector3.UnitY * 0.2f,end,true,default));
session.Stop();
session.Move([..arriving.Skip(1)],true);
var landing = ActiveSteps()[^1];
Check(log.Last().Contains("native") && Actions().SequenceEqual(["Fly","Land"]) &&
      session.Remaining[^1] == end && session.Remaining[^2].Y > end.Y &&
      Radius(landing) is null or 0,
    "Questionable flight preserves native approach and must touch down despite follow tolerance");
// Exercise Navex's real completion and steering rules without reading game memory.
// InFlight=true short-circuits the executor's native GameControlService probe.
using (context.EnterContextualReflection())
{
    var condition = DispatchProxy.Create(dalamud.Require("Dalamud.Plugin.Services.ICondition"),typeof(Proxy));
    ((Proxy)condition).Handler = (method,values) => method.Name == "get_Item" && values[0]?.ToString() == "InFlight";
    var executorType = Runtime("NavigationMoveExecutor");
    var gameControl = unified ? New(controlType,condition) : null;
    var executor = Wire(executorType,data,service,store,gameControl,condition);
    var real = new NavexRuntime(data,service,store,executor,player,gameControl ?? control,Begin,Stop,Resolve);
    Check(real.CurrentId == 0 && real.MovementAllowed, "bind actual executor including path and index getters");
    if (unified)
    {
        ((Proxy)condition).Handler = (method,values) => method.Name == "get_Item" && values[0]?.ToString() == "Diving";
        Check(real.Mode(end,true) == 0, "diving state from real GameControlService");
        ((Proxy)condition).Handler = (method,values) => method.Name == "get_Item" && values[0]?.ToString() == "InFlight";
    }
    var justAbove = end + Vector3.UnitY * 0.1f;
    object InvokeExecutor(string name, params object[] values) =>
        (executorType.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(executorType.FullName, name)).Invoke(executor, values)!;
    // 1.0.8 split landing from continuous steering. DriveLand projects onto live
    // game collision, so verify the handoff without calling the native game.
    var segmentFollower = nav.GetType("Navex.Runtime.Execution.SegmentFollower");
    if ((segmentFollower ?? nav.GetType("Navex.Runtime.Execution.ContinuousPathFollower")) is { } follower)
    {
        var action = landing.GetType().Property("Action").GetValue(landing)!;
        var follows = follower.Method(segmentFollower == null ? "IsContinuousAction" : "IsSegmentAction", action.GetType());
        var driver = nav.Require("Navex.Runtime.Execution.FlightStepDriver");
        Check((bool)follows.Invoke(null, [Enum.Parse(action.GetType(), "Fly")])! &&
              !(bool)follows.Invoke(null, [action])! &&
              driver.Method("DriveLand", landing.GetType(), typeof(Vector3)).ReturnType.Name == "StepDriveResult",
            $"{follower.Name} follows flight but hands landing to the dedicated flight driver");
    }
    else if (nav.GetType("Navex.Runtime.Execution.StepArrivalEvaluator") is { } evaluator)
        Check(!(bool)evaluator.GetMethod("IsStepReached")!.Invoke(null,[gameControl,landing,null,justAbove,justAbove,true])!,
            "Navex does not finish landing while airborne");
    else
        Check(!(bool)InvokeExecutor("IsStepReached",landing,justAbove,justAbove,true) &&
              ((Vector3)InvokeExecutor("ResolveDriveTarget",landing,justAbove)).Y < end.Y,
            "Navex keeps descending while airborne inside the normal arrival tolerance");
}
var hover = end + Vector3.UnitY * 2.6f;
var blockedApproach = new AvoidZone(Vector3.Lerp(airborne,arriving[^2],0.5f),1.5f);
var diverted = Finish(session.Plan(airborne,end,true,default,0,blockedApproach));
Check(diverted.Count >= 4 && diverted[^1] == end && blockedApproach.Clear(airborne,[..diverted],true),
    "detour around blocked flight approach");
session.Move([..diverted.Skip(1)],true);
Check(Actions()[^1] == "Land" && log.Last().Contains("native"),"detour preserves native final descent");
Check(Finish(session.Plan(airborne,end,true,default,0,new AvoidZone(end,1))).Count == 0,
    "reject a blocked landing instead of routing through it");
if (unified)
{
    var remote = Finish(session.Plan(new Vector3(18,12,8),end,true,default,0,new AvoidZone(new(50,50,50),1)));
    Check(remote.Count >= 3 && remote[^1] == end, "remote hybrid avoidance query infers start state");
    var avoidedFlight = Finish(session.Plan(airborne,hover,true,default,0,new AvoidZone(new(50,50,50),1)));
    Check(avoidedFlight.Count >= 2 && avoidedFlight[^1] == hover, "pure flight avoidance query");
}
session.Move([hover,end],true);
Check(Actions().SequenceEqual(["Fly","Land"]) && session.Remaining.SequenceEqual([hover,end]),
    "edited flight restores the final descent without duplicating the endpoint");
session.Move([..Finish(session.Plan(airborne,hover,true,default)).Skip(1)],true);
Check(Actions().SequenceEqual(["Fly"]) && session.Remaining[^1] == hover, "intentional airborne endpoint stays in flight");
session.Move([hover],true);
Check(Actions().SequenceEqual(["Fly"]), "external hovering waypoint stays in flight");
session.Move([..Finish(session.Plan(airborne,end,true,default,3)).Skip(1)],true);
Check(Actions().SequenceEqual(["Fly"]), "explicit flight range does not force landing");
session.Move([..Finish(session.Plan(airborne,end with { Y = 11 },true,default)).Skip(1)],true);
Check(Actions().SequenceEqual(["Fly"]), "unreachable floor does not trigger landing");
Check(Finish(session.Plan(airborne,end,false,default)).Count == 0, "no ground path from midair without a floor");
player.ReferencePosition = start with { Y = 12 };
Check(Finish(session.Plan(player.ReferencePosition,end,false,default)).Count == 0,
    "do not descend through an unreachable upper floor");
player.ReferencePosition = start with { Y = 4 };
var walking = Finish(session.Plan(player.ReferencePosition,end,false,default));
session.Move([..walking.Skip(1)],false);
Check(log.Last().Contains("native") && Actions().SequenceEqual(["Land","Walk"]) &&
      session.Remaining.SequenceEqual([start,end]), "land below, not on the overhead floor, before native walking");
session.Move([end],false);
Check(Actions().SequenceEqual(["Land","Walk"]), "edited ground route lands first");
player.ReferencePosition = start with { Y = 2 };
var shortFlight = Finish(session.Plan(player.ReferencePosition,end,true,default));
session.Move([..shortFlight.Skip(1)],true);
Check(Actions().SequenceEqual(unified ? ["Fly","Land"] : ["Land","Walk"]), "short hybrid route lands before completion");
if (unified)
{
    control.AllowFlight = false;
    var fallbackWalk = Finish(session.Plan(player.ReferencePosition,end,true,default));
    session.Move([..fallbackWalk.Skip(1)],true);
    Check(Actions().SequenceEqual(["Land","Walk"]), "1.0 hybrid walking fallback lands first");
    control.AllowFlight = true;
}
session.Stop();
ulong UnexpectedMove(Vector3 _, int mode, float range) => throw new Exception("landing bypassed");
void FinishSimple()
{
    if (!SpinWait.SpinUntil(() => { session.Tick(); return !session.SimplePending; },5000)) throw new TimeoutException();
}
Check(session.Simple(end,false,0,UnexpectedMove) && session.SimplePending, "airborne SimpleMove starts landing plan");
session.MovementAllowed = false;
FinishSimple();
Check(session.Running && !exec.MovementAllowed && Actions().SequenceEqual(["Land","Walk"]),
    "SimpleMove lands before walking and respects pause");
session.MovementAllowed = true;
player.ReferencePosition = airborne;
Check(session.Simple(end,true,0,UnexpectedMove) && session.PendingCount == 1, "SimpleMove exact flight plans approach");
FinishSimple();
Check(session.Running && Actions().SequenceEqual(["Fly","Land"]), "SimpleMove flight touches down");
if (unified)
{
    Check(session.Simple(end,true,3,UnexpectedMove), "1.0 simple flight with radius uses the flight planner");
    FinishSimple();
    Check(session.Running && Actions().SequenceEqual(["Fly"]) &&
        (stepRadius ? Radius(FirstStep()) == 3f : Math.Abs(Vector3.Distance(session.Remaining[^1],end) - 3) < 0.05f),
        "1.0 simple flight with radius skips landing and preserves final radius");
}
session.Simple(end,true,0,UnexpectedMove);
session.CancelAll();
session.Tick();
Check(!session.SimplePending && !session.Running && exec.CurrentPlanID == 0, "cancel pending SimpleMove landing");
session.Simple(end,true,0,UnexpectedMove);
session.Stop();
session.Tick();
Check(!session.SimplePending && exec.CurrentPlanID == 0, "Path.Stop prevents a late landing");
session.Simple(end,true,0,UnexpectedMove);
exec.CurrentPlanID = 9999;
session.Tick();
Check(!session.SimplePending && exec.CurrentPlanID == 9999, "landing cannot replace another plugin's new move");
Stop();
exec.IsFlying = false;
player.ReferencePosition = start;
session.Move([end],false);
Check(Actions().SequenceEqual(["Walk"]), "no landing after touchdown");
exec.CurrentPlanID = 9999;
session.Stop();
Check(exec.CurrentPlanID == 9999 && !session.Running,"do not stop another plugin's plan");
try { session.Move([end],false); throw new Exception("foreign movement replaced"); }
catch (InvalidOperationException) { Check(exec.CurrentPlanID == 9999,"MoveTo cannot replace another plugin's plan"); }
Check(!session.Simple(end,false,0,UnexpectedMove) && !session.Simple(end,false,1,UnexpectedMove) &&
      !session.Simple(hover,true,0,UnexpectedMove), "SimpleMove cannot replace another plugin's plan");
exec.CurrentPlanID = 0;
Check(exec.IsRunning && !session.Simple(end,false,0,UnexpectedMove),"protect unnumbered Navex.ExecutePath movement");
Stop();
Check(session.Plan(start,end,false,cts.Token).IsCanceled, "pre-cancel");
Check(session.Simple(end,false,1,(v,m,r) => { exec.IsRunning = false; return exec.CurrentPlanID = 123; }) &&
      session.SimplePending && !session.Simple(end,false,0,(_,_,_)=>999), "reject concurrent SimpleMove while planning");
exec.IsRunning = true;
Check(session.Running && !session.SimplePending,"SimpleMove execution");
session.Stop();
// Issue 1: callers poll Path.IsRunning right after changing the destination.
session.Move([end],false);
var oldRoute = exec.CurrentPlanID;
var turn = Vector3.Lerp(start,end,0.5f);
Check(session.Simple(turn,false,0,UnexpectedMove) && session.Running && session.SimplePending &&
      exec.CurrentPlanID == oldRoute, "retarget keeps following the old route while planning");
FinishSimple();
Check(session.Running && exec.CurrentPlanID != oldRoute && session.Remaining[^1] == turn, "retarget switches to the new route");
session.Simple(end,false,0,UnexpectedMove);
session.Stop();
session.Tick();
Check(!session.Running && !session.SimplePending && exec.CurrentPlanID == 0, "stop during retarget cancels both routes");
session.Move([end],false);
session.Simple(new(1000,1000,1000),false,0,UnexpectedMove);
Check(SpinWait.SpinUntil(() => { session.Tick(); return !session.Running; },5000), "failed retarget stops the outdated route");
session.Stop();
session.Move([end],false);
session.Simple(turn,false,0,UnexpectedMove);
exec.CurrentPlanID = 9999;
session.Tick();
Check(!session.SimplePending && exec.CurrentPlanID == 9999, "retarget yields to another plugin");
Stop();
var bad = Finish(session.Plan(start,new(1000,1000,1000),false,default));
Check(bad.Count == 0,"failed plans do not export a fake start");
Check(backend.Nearest(new(5,10.9f,5), 1, 8, true)?.Y == 11, "nearest ground point");
Check(backend.Nearest(new(5,10.9f,5), 1, 8, false)?.Y == 6, "nearest reachable");
Check(backend.Contains(new(2,1,2), 0.5f, false) && !backend.Contains(new(20,1,2), 0.5f, false), "point over mesh");
var bmp = Path.Combine(AppContext.BaseDirectory, "test.bmp");
var bounds = backend.Bitmap([start], bmp, 1);
var bytes = File.ReadAllBytes(bmp);
Check(bounds == (new Vector3(0,1,0), new Vector3(10,1,10)), "single start bitmap bounds");
Check(bytes.Length == 102 && bytes[0] == 66 && bytes[1] == 77 && BitConverter.ToInt32(bytes,10) == 62 &&
    BitConverter.ToInt32(bytes,18) == 10 && BitConverter.ToInt32(bytes,22) == -10 &&
    BitConverter.ToInt16(bytes,28) == 1 && BitConverter.ToInt32(bytes,38) == 1024 &&
    bytes[62] == 0 && bytes[63] == 63 && bytes[65] == 255, "1bpp BMP header, scanlines, palette offset and padding");
var high = new Vector3(5,6,5);
Check(backend.Bitmap([start,high],bmp,0.5f).Item2.Y == 6, "multi-level multi-source bitmap");
Check(backend.Bitmap([start,high],bmp,1,new(0,5,0),new(10,7,10)).Item1.Y == 6, "bounded multi-source bitmap");
Check(backend.Bitmap([start],bmp,1,new(0,0,0),new(10,2,10)).Item2.Y == 1, "bounded single-source bitmap");
BitmapExport.Save([[new(0,0,0),new(0,0,4),new(4,0,0)]],bmp,1);
bytes = File.ReadAllBytes(bmp);
Check(bytes[62] == 15 && bytes[74] == 127, "triangle raster order and edge inclusion");
// Two adjacent quads. A seed on the left must also paint the connected right side.
var connected = geometry.Connected();
IGroundQuery query = surface ? SurfaceQuery.Bind(connected.GetType()) : new FloorQuery(connected.GetType(),core);
var pair = query.Bitmap(connected,[start],bmp,1,null,null);
Check(pair.Item2.X == 10 && File.ReadAllBytes(bmp)[63] == 63, "bitmap traverses connected neighbors");
var clipped = query.Bitmap(connected,[start],bmp,1,new(5,0,0),new(10,2,5));
Check(clipped.Item1.X == 5, "bounds do not interrupt flood fill");
Check(query.Approach(mesh, start, high) == new Vector3(5,1,5),
    "surface projection stays on the connected floor");

if (surface)
{
    Check(backend.Floor(new(10.4f, 4, 10.4f), false, 0.5f) == new Vector3(10, 1, 10) &&
          backend.Floor(new(10.5f, 4, 10.5f), false, 0.5f) == new Vector3(10, 1, 10) &&
          backend.Floor(new(10.6f, 4, 10.4f), false, 0.5f) == null, "square floor probe includes corners only within bounds");
    Check(backend.Floor(new(5, 1024, 5), false, 2048) == high &&
          backend.Floor(new(5, 1024, 5), true, 2048) == high with { Y = 11 },
        "large surface query keeps highest eligible floor");
    Check(backend.Nearest(start, -1, 1, true) == null && backend.Nearest(start, 1, float.NaN, false) == null &&
          backend.Floor(start, true, float.PositiveInfinity) == null && !backend.Contains(new(float.NaN, 1, 2), 1, true),
        "surface queries reject invalid extents and coordinates");
    var built = geometry.BuildTerrain();
    Publish([New(snapshot.GetType(), "built", built, null, links)]);
    var world = built.GetType().Property("Surface").GetValue(built)!;
    var tiles = (Array)world.GetType().Property("CompactTiles").GetValue(world)!;
    var fineTile = tiles.Cast<object>().First(t => (int)t.GetType().Property("FineCellCount").GetValue(t)! > 0);
    Check(tiles.Length > 1, "native terrain includes packed fine cells and multiple tiles");
    var fineStart = ((Array)fineTile.GetType().Property("Nodes").GetValue(fineTile)!).Length;
    var finePoint = (Vector3)fineTile.GetType().Method("GetNodeWorldPosition", typeof(int)).Invoke(fineTile, [fineStart])!;
    Check(backend.Nearest(finePoint, 0, 0.1f, false) == finePoint &&
          backend.Floor(finePoint + Vector3.UnitY, false, 0) == finePoint, "packed fine cell preserves its safe point");
    Vector3 left = new(-4, 1, 12), right = new(4, 1, 12);
    var ceiling = left with { Y = 7 };
    var lower = backend.Floor(left with { Y = 5.9f }, false, 0);
    var upper = backend.Floor(ceiling, false, 0);
    Check(lower is { Y: > 0.95f and < 1.05f } && upper is { Y: > 5.95f and < 6.05f },
        $"native builder stacked floors {lower}, {upper}");
    Check(backend.IsLandable(left with { Y = 4 }) && !backend.IsLandable(ceiling) &&
          backend.Contains(ceiling, 1.5f, false), "native unlandable surface is walkable but blocks descent");
    session.Move([ceiling with { Y = 6 }], true);
    Check(Actions().SequenceEqual(["Fly"]), "edited flight does not add Land to an unlandable platform");
    session.Stop();
    var crossing = Finish(session.Plan(left, right, false, default));
    Check(crossing.Count > 1 && Vector3.Distance(crossing[^1], right) < 0.1f, "native path crosses a tile boundary");
    var (lowBound, highBound) = backend.Bitmap([left], bmp, 1);
    Check(lowBound.X < -4 && highBound.X > 4 && highBound.X < 20 && highBound.Y < 6,
        $"bitmap follows tile connections without painting other platforms {lowBound}, {highBound}");
    Check(backend.Bitmap([left], bmp, 1, new(2, 0, 0), new(13, 3, 20)).Item1.X >= 2,
        "clip box on a neighboring tile retains the connection to the seed");
    Publish([snapshot]);
}

// Two connected quads end at X=10. The NPC stands on a separate island at X=12.
// Navex's partial plan stops at the portal between the connected quads (X=5).
var islandMesh = geometry.Islands();
var islandGround = Named(terrain.GetType(),(geometryName,islandMesh));
Publish([New(snapshot.GetType(),"island",islandGround,null,links)]);
var npc = new Vector3(12.25f,1,2.5f);
var closer = Finish(session.Plan(start,npc,false,default));
Check(closer.Count >= 3 && closer[0] == start && closer[^2] == closer[^1] && closer[^1] == new Vector3(10,1,2.5f) &&
      Vector3.Distance(closer[^1],npc) < 3 && closer.All(p => p.X <= 10),
    "replanned ground path reaches interaction range without crossing the gap");
session.Move([..closer.Skip(1)],false);
Check(log.Last().Contains("native") && session.Remaining.SequenceEqual(closer.Skip(1).SkipLast(1)),
    "replanned route survives Questionable Skip(1) as a native path");
session.Stop();
Check(Finish(session.Plan(start,npc,false,default,1)).Count == 0, "explicit tolerance does not accept the partial");
Check(Finish(session.Plan(start,npc,false,default,0,new AvoidZone(npc,0))).SequenceEqual(closer),
    "zero-radius avoidance preserves ordinary ground planning");
Check(Finish(session.Plan(start,npc,false,default,0,new AvoidZone(new(100,0,100),1))).Count == 0,
    "avoidance does not reuse an unconstrained partial");
// Simulate AutoDuty's actual advance predicate and the framework order where
// Navex completes a plan before the bridge gets its next Update.
bool Advance() => !session.SimplePending && session.RemainingCount == 0;
void Complete(string state)
{
    var finish = store.GetType().GetMethod("CompleteExecution")!;
    finish.Invoke(store,[exec.CurrentPlanID,Enum.Parse(finish.GetParameters()[1].ParameterType,state)]);
    Stop();
}
void PartialMove()
{
    player.ReferencePosition = start;
    Check(session.Simple(npc,false,0,UnexpectedMove) && !Advance(), "AutoDuty waits during ground planning");
    FinishSimple();
    Check(!Advance() && session.Running && session.Remaining.SequenceEqual(closer.Skip(1).SkipLast(1)),
        "SimpleMove executes refined native ground corridor, never the unreachable gap");
}
PartialMove();
player.ReferencePosition = new Vector3(13,1,4);
Complete("Arrived");
FinishSimple();
Check(session.Running && session.Remaining[^1] == npc, "retry from new position reaches original target");
session.Stop();
PartialMove();
session.CancelAll();
Complete("Arrived");
session.Tick();
Check(Advance(), "cancel-all clears continuation while leaving current segment alone");
PartialMove();
player.ReferencePosition = closer[^1];
Complete("Arrived");
Check(!Advance(), "no false arrival between partial segment and retry");
session.Tick();
Check(!Advance(), "incomplete goal remains pending after first retry");
session.Stop();
now += 10000;
session.Tick();
Check(Advance() && !session.Running, "stop drops pending ground retry");
PartialMove();
Complete("UserCanceled");
session.Tick();
Check(Advance() && !session.Running, "manual cancellation must not restart a partial");
PartialMove();
Complete("StuckAborted");
session.Tick();
Check(Advance() && session.SimpleFailure?.Contains("StuckAborted") == true,"report Navex stuck abort");
PartialMove();
Complete("Arrived");
exec.CurrentPlanID = 999;
session.Tick();
Check(Advance() && exec.CurrentPlanID == 999, "takeover cancels continuation");
Stop();
PartialMove();
player.ReferencePosition = npc;
Complete("Arrived");
session.Tick();
Check(Advance() && session.SimpleFailure == null, "skip retry when player already reached original goal");
PartialMove();
player.ReferencePosition = closer[^1];
Complete("Arrived");
Check(SpinWait.SpinUntil(() => { now += 5000; session.Tick(); return Advance() || session.Running; },5000) &&
      session.SimpleFailure != null && !session.Running, "unreachable goal exhausts bounded retries without phantom movement");
player.ReferencePosition = start;
session.Stop();
Publish([snapshot]);
// Replay AutoDuty's repeated boss-target polling against an unreachable target.
// This fixture has no dungeon geometry, so this tests the failure protocol only.
var boss = new Vector3(660,-15,-139);
var messages = log.Count;
Check(session.Simple(boss,false,0,UnexpectedMove),"begin unavailable boss route");
void WaitForResult(int expected)
{
    Check(SpinWait.SpinUntil(() => { session.Tick(); return log.Count > messages; },5000) &&
          session.SimplePending && !session.Running, $"pending through empty result {expected}");
    messages = log.Count;
}
WaitForResult(1);
for (var attempt = 0; attempt < 3; ++attempt)
{
    now += (500L << attempt) - 1;
    for (var frame = 0; frame < 100; frame++)
    {
        session.Tick();
        if (Advance() || session.Simple(boss,false,0,UnexpectedMove))
            throw new Exception("duplicate poll bypassed recovery");
    }
    Check(log.Count == messages,"no resubmission during backoff");
    now++;
    WaitForResult(attempt + 2);
}
session.Tick();
Check(Advance() && session.SimpleFailure != null, "finite empty-route recovery reports failure");
Check(session.Simple(boss,false,0,UnexpectedMove),"allow a fresh request after failure");
messages = log.Count;
WaitForResult(1);
Check(session.Simple(end,false,0,UnexpectedMove), "new target replaces retry");
FinishSimple();
Check(session.Running && session.Remaining[^1] == end && session.SimpleFailure == null,
    "new target wins over stale retry");
exec.MovementAllowed = false;
session.Tick();
session.Stop();
Check(!session.MovementAllowed, "Navex pause state retained after stop");
session.MovementAllowed = true;
var near = Finish(session.Plan(start,end,false,default,10));
Check(near[^1] == start, "ground planning with range");
session.Tolerance = 0.35f;
session.Move([..near.Skip(1)], false);
bool RadiusKept() => stepRadius ? Radius(FirstStep()) == 10 :
    (float)exec.Path!.GetType().Property("DestinationTolerance").GetValue(exec.Path)! == 10;
Check(RadiusKept() && log.Last().Contains("native"), "native path preserves requested radius");
session.Tolerance = 0.5f;
Check(RadiusKept(), "live tolerance does not overwrite requested radius");
Check(!Arrives(session.Remaining[^1]), "a requested radius is not widened by the follow tolerance");
session.Stop();
var avoided = Finish(session.Plan(start,end,false,default,0,new AvoidZone(new(4,1,4),1)));
Check(avoided.Count >= 3 && avoided[^1] == end && new AvoidZone(new(4,1,4),1).Clear(start,[..avoided],false),
    "real ground planner takes a detour outside exclusion");
Check(Finish(session.Plan(start,end,false,default,0,new AvoidZone(end,2))).Count == 0, "reject destination in exclusion");
Check(Finish(session.Plan(start,end,false,default,0,new AvoidZone(new(100,0,100),1))).Count >= 2,
    "avoidance accepts clear path");
Check(new AvoidZone(start,3).Clear(start,[end],false), "can leave an avoidance zone");
var queued1 = session.Plan(start,end,false,default);
var queued2 = session.Plan(start,end,false,default);
Check(session.PendingCount == 2 && session.QueuedCount == 1, "queued count");
session.CancelAll();
Check(queued1.IsCanceled && queued2.IsCanceled && session.PendingCount == 0, "cancel active and queued requests");
session.MovementAllowed = false;
session.Move([end],false);
Check(!exec.MovementAllowed && !session.MovementAllowed,"pause survives move start");
session.MovementAllowed = true;
Check(exec.MovementAllowed,"resume owned move");
session.Stop();
session.MovementAllowed = false;
Check(session.Simple(end,false,0,UnexpectedMove) && session.SimplePending && !session.MovementAllowed,
    "SimpleMove respects pause while planning");
FinishSimple();
Check(session.Running && !session.MovementAllowed, "SimpleMove remains paused on execution");
session.MovementAllowed = true;
Check(exec.MovementAllowed, "SimpleMove can resume");
session.Stop();
Check(!session.Simple(new(float.NaN, 0, 0), true, 0, (_, _, _) => throw new Exception("invalid move")),
    "SimpleMove rejects non-finite targets before dispatch");
Check(Finish(session.Plan(new(float.NaN,0,0),end,true,default)).Count == 0 &&
    Finish(session.Plan(start,new(float.PositiveInfinity,0,0),false,default)).Count == 0,
    "invalid coordinates rejected before probing zone data");
var camera = CameraAlignment.Step(new(1,0,0),0,0,0.05f);
Check(Math.Abs(camera.H + MathF.PI/10) < 0.0001f && Math.Abs(camera.V + MathF.PI/12) < 0.0001f, "camera yaw speed and pitch");
var config = new ConfigStore();
var controls = new NavexControls(config,new MainWindow(),new FlagWorld()) { AutoLoad = true, Dtr = true, Window = true };
Check(controls.AutoLoad && controls.Dtr && controls.Window && config.Saves == 2, "window, DTR and autoload");
Check(controls.Flag() == new Vector2(5,3), "flag marker binding");
Check(new NavexControls(config,new MainWindow(),new FlagWorld { CurrentTerritoryID = 2 }).Flag() == null,
    "cross-territory flag ignored");
var stale = session.Plan(start,end,false,default);
session.Simple(end,true,0,UnexpectedMove);
data.GetType().Method("Clear").Invoke(data,null);
session.Tick();
Check(stale.IsCanceled && !session.SimplePending && !session.Running && backend.Floor(start,true,1)==null,"scene invalidation");
var staleId = new PathCodec(store).Execute(exec.Path!,end,backend.Epoch()-1,_ => throw new Exception("stale execution"));
Check(staleId == 0, "reject external route on epoch mismatch");
if (unified)
{
    var diveType = core.Require("Navex.Core.Data.Ground.DiveLayerData");
    // Only newer Navex stores the water ceiling.
    var diveLayer = Named(diveType,("originX",0f),("originZ",0f),("cellSize",12f),("countX",1),("countZ",1),
        ("entryHeights",new[]{6f}),("exitHeights",new[]{5f}),("ceilingHeights",new[]{5f}));
    var water = Named(terrain.GetType(),(geometryName,mesh),("diveLayer",diveLayer));
    Publish([New(snapshot.GetType(),"water",water,airspace,links)]);
    exec.IsDiving = true;
    player.ReferencePosition = start;
    var dive = Finish(session.Plan(start,end,true,default));
    session.Move([..dive.Skip(1)],true);
    Check(log.Last().Contains("native") && Actions().SequenceEqual(["DiveMove"]), "1.0 underwater hybrid path");
    session.Stop();
}
if (data.GetType().GetProperty("CurrentLinkCatalog") is { } catalogProperty)
{
    // One link joins the lower floor to the otherwise disconnected floor above it.
    var descriptorType = nav.Require("Navex.Game.Scene.Links.SceneLinkDescriptor");
    var kind = Enum.Parse(core.Require("Navex.Core.Data.LogicalLinkKind"),"Teleport");
    var domain = Enum.Parse(core.Require("Navex.Core.Data.NavigationDomainMask"),"Ground");
    var linkType = core.Require("Navex.Core.Data.LogicalLink");
    Vector3 below = new(3,1,3), above = new(3,6,3);
    var allLinks = Array.CreateInstance(linkType,1);
    allLinks.SetValue(New(linkType,1,below,above,kind,false,1f,0f,domain),0);
    var linkSet = New(links!.GetType(),allLinks);
    var unlocked = false;
    var checks = 0;
    var mainThread = Environment.CurrentManagedThreadId;
    object condition;
    using (context.EnterContextualReflection())
        condition = DispatchProxy.Create(nav.Require("Navex.Game.Scene.Links.Abstracts.ILinkCondition"),typeof(Proxy));
    ((Proxy)condition).Handler = (_,_) =>
    {
        if (Environment.CurrentManagedThreadId != mainThread) throw new Exception("link condition read off the framework thread");
        checks++;
        return unlocked;
    };
    var descriptors = (System.Collections.IDictionary)New(typeof(Dictionary<,>).MakeGenericType(typeof(int),descriptorType));
    descriptors.Add(1,New(descriptorType,"test",below,above,kind,domain,false,1f,0f,condition,null));
    var linkedCatalog = New(catalogProperty.PropertyType,descriptors,linkSet);
    data.GetType().GetMethod("Publish")!.Invoke(data,[New(snapshot.GetType(),"links",terrain,null,linkSet),linkedCatalog]);
    exec.IsDiving = exec.IsFlying = false;
    player.ReferencePosition = start;
    foreach (var fly in new[]{false,true})
    {
        unlocked = false;
        checks = 0;
        var locked = Finish(session.Plan(start,high,fly,default));
        Check(checks > 0 && locked.All(p => p.Y < 6), $"locked link is not used, fly={fly}");
        unlocked = true;
        Check(Finish(session.Plan(start,high,fly,default)) is { Count: > 1 } open && open[^1] == high,
            $"unlocked link is used, fly={fly}");
    }
}
Console.WriteLine($"{passed} passed");

sealed record ExtendedStep(string Action, Vector3 Start, int LinkID = 3, string? Note = null);
static class Fixture
{
    // Let Navex populate its own service collection without starting its game lifecycle.
    // A test stub implementing a planner interface does not prove that interface is registered.
    public static HashSet<Type> Registrations(Assembly nav)
    {
        var add = nav.Require("Navex.Hosting.ServiceCollectionExtensions").GetMethod("AddNavexServices")!;
        var args = add.GetParameters();
        var collection = args[0].ParameterType.Assembly.Require("Microsoft.Extensions.DependencyInjection.ServiceCollection");
        var services = (System.Collections.IEnumerable)Activator.CreateInstance(collection)!;
        var pi = DispatchProxy.Create(args[1].ParameterType, typeof(Proxy));
        var file = new FileInfo(nav.Location);
        var manifest = DispatchProxy.Create(args[1].ParameterType.Property("Manifest").PropertyType, typeof(Proxy));
        ((Proxy)manifest).Handler = (m, _) => m.Name == "get_Name" ? "Navex" : null;
        ((Proxy)pi).Handler = (m, _) => m.Name switch
        {
            "get_AssemblyLocation" => file,
            "get_ConfigDirectory" => file.Directory,
            "get_Manifest" => manifest,
            _ => throw new NotSupportedException(m.Name)
        };
        add.Invoke(null, [services, pi]);
        return services.Cast<object>().Select(s => (Type)s.GetType().Property("ServiceType").GetValue(s)!).ToHashSet();
    }

    public static object Build(Type type, Func<ParameterInfo, object?> value)
    {
        var constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        return constructor.Invoke([.. constructor.GetParameters().Select(p => value(p) ?? (p.HasDefaultValue ? p.DefaultValue : null))]);
    }
    public static object Wire(Type type, params object?[] services) =>
        Build(type, p => services.FirstOrDefault(p.ParameterType.IsInstanceOfType));
}
sealed class ConfigStore
{
    public Config Current { get; } = new();
    public int Saves { get; private set; }
    public void Save() => Saves++;
}
sealed class Config { public bool AutoLoadNavmesh { get; set; } public bool EnableDTR { get; set; } }
sealed class MainWindow { public bool IsOpen { get; set; } }
sealed record FlagMarker(Vector2 Position, uint TerritoryID = 1);
sealed class FlagWorld
{
    public uint CurrentTerritoryID { get; init; } = 1;
    public bool TryGetFlagMarker(out FlagMarker marker) { marker = new(new(5,3)); return true; }
}
sealed class Player { public Vector3 ReferencePosition { get; set; } }
sealed class GameControl(Executor executor)
{
    public bool IsDiving() => executor.IsDiving;
    public bool IsFlying() => executor.IsFlying;
    public bool AllowFlight { get; set; } = true;
    public bool IsFlightZoneAllowed() => AllowFlight;
    public bool IsDiveUnlocked() => true;
}
sealed class Executor
{
    public bool IsFlying { get; set; }
    public bool MovementAllowed { get; set; } = true;
    public bool IsDiving { get; set; }
    public ulong CurrentPlanID { get; set; }
    public bool IsRunning { get; set; }
    public object? Path { get; set; }
    public object? GetActivePath() => Path;
    public int StepIndex { get; set; }
    public int GetActiveStepIndex() => StepIndex;
    public List<Vector3> Waypoints { get; set; } = [];
}
