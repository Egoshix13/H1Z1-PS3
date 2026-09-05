using System.Reflection;
using System.Text.Json;

if (args.Length != 2) { Console.Error.WriteLine("Usage: WeaponTableInspect <server-dll> <new-json-output>"); return 2; }
// Uses the server's existing parser, asset identity and lossless round-trip checks, in a
// separate process. Neither the running server nor the captured asset is modified.
var type = Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("LoginServer.Zone.ZoneWeaponDefinitions", true)!;
const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
if (!(bool)type.GetMethod("TryLoadCapturedTable", flags)!.Invoke(null, null)!) return 1;
object table = type.GetField("_capturedTable", flags)!.GetValue(null)!;
using var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write);
JsonSerializer.Serialize(file, table, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine($"Verified captured weapon table exported to {Path.GetFullPath(args[1])}");
return 0;
