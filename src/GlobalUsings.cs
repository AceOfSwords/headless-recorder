// Rectangle, Point and Size come from System.Drawing.Primitives, which is part of the base
// runtime and trims cleanly - unlike System.Drawing.Common (GDI+), which went out with
// Windows Forms. Only the geometry types are used; nothing here draws.
global using System.Drawing;
