namespace RptStudio.Core.Legacy85;

// A Crystal 8.5 chart as the archive stores it. The definition names the drawing
// template stream ("CHART <number>l"), the summary it plots and its title; the
// placed object adds the remaining captions.
internal sealed record LegacyChartDefinition(int Template, int Summary, string Title, byte[] Options);

// Size is the chart's width and height in thousandths of an inch. Captions are
// subtitle, footnote, two unused slots, category axis, value axis and series title.
internal sealed record LegacyChart(LegacyChartDefinition Definition, int[] Size, string[] Captions, int[] Thumbnail);
