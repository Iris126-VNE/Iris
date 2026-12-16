var filter = SpecString("filter", "BIENBAO");
var instances = Elements<FamilyInstance>()
    .Where(fi =>
    {
        var fam = fi.Symbol?.FamilyName ?? "";
        var typ = fi.Symbol?.Name ?? "";
        return string.IsNullOrWhiteSpace(filter)
            || fam.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
            || typ.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
    })
    .Select(fi =>
    {
        var pt = (fi.Location as LocationPoint)?.Point;
        return new
        {
            id = ElementIdValue(fi.Id),
            family = fi.Symbol?.FamilyName ?? "",
            type = fi.Symbol?.Name ?? "",
            xMeter = pt != null ? Math.Round(UnitUtils.ConvertFromInternalUnits(pt.X, UnitTypeId.Meters), 3) : (double?)null,
            yMeter = pt != null ? Math.Round(UnitUtils.ConvertFromInternalUnits(pt.Y, UnitTypeId.Meters), 3) : (double?)null,
            zMeter = pt != null ? Math.Round(UnitUtils.ConvertFromInternalUnits(pt.Z, UnitTypeId.Meters), 3) : (double?)null,
            mark = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "",
            comments = fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? ""
        };
    })
    .ToList();

return new
{
    filter,
    count = instances.Count,
    items = instances.Take(500).ToList(),
    truncated = instances.Count > 500
};
