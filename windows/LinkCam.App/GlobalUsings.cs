// WPF projects don't import System.IO implicitly (to avoid a clash with System.Windows.Shapes.Path).
// Nothing in LinkCam uses Shapes, so import it everywhere.
global using System.IO;
