var levels = Elements<Level>()
    .OrderBy(l => l.Elevation)
    .Select(l => new
    {
        id = ElementIdValue(l.Id),
        name = l.Name,
        elevationMeter = Math.Round(UnitUtils.ConvertFromInternalUnits(l.Elevation, UnitTypeId.Meters), 4)
    })
    .ToList();

var grids = Elements<Grid>()
    .Select(g => new { id = ElementIdValue(g.Id), name = g.Name })
    .OrderBy(g => g.name)
    .ToList();

var sheets = Elements<ViewSheet>()
    .Where(s => !s.IsPlaceholder)
    .OrderBy(s => s.SheetNumber)
    .Select(s => new { id = ElementIdValue(s.Id), number = s.SheetNumber, name = s.Name })
    .ToList();

var categories = new FilteredElementCollector(Doc)
    .WhereElementIsNotElementType()
    .Where(e => e.Category != null)
    .GroupBy(e => e.Category.Name)
    .Select(g => new { category = g.Key, count = g.Count() })
    .OrderByDescending(x => x.count)
    .Take(25)
    .ToList();

return new
{
    title = Doc.Title,
    isFamilyDocument = Doc.IsFamilyDocument,
    levelCount = levels.Count,
    gridCount = grids.Count,
    sheetCount = sheets.Count,
    levels,
    grids,
    sheets,
    topCategories = categories
};
