using Verbic.Localization.Validation;
try
{
    var errors = CatalogValidator.Check(args);
    foreach (var error in errors) Console.Error.WriteLine("Localization error: " + error);
    if (errors.Count > 0) return 1;
    Console.WriteLine("Language packs and source references are consistent.");
    return 0;
}
catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
