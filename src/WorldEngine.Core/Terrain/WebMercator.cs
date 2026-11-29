using System;
using WorldEngine.Core.Geodesy;

namespace WorldEngine.Core.Terrain
{
    public readonly struct ProjectedCoordinate
    {
        public ProjectedCoordinate(double x,double y){if(!Finite(x)||!Finite(y))throw new ArgumentOutOfRangeException(nameof(x));X=x;Y=y;}
        public double X{get;} public double Y{get;}
        private static bool Finite(double v)=>!double.IsNaN(v)&&!double.IsInfinity(v);
    }

    public static class WebMercator
    {
        public const int Epsg=3857;
        public const double EarthRadiusMeters=6378137d;
        public const double MaximumLatitudeDegrees=85.0511287798066d;
        public static ProjectedCoordinate Forward(Wgs84Coordinate c)
        {
            if(c.LatitudeDegrees>MaximumLatitudeDegrees||c.LatitudeDegrees< -MaximumLatitudeDegrees)throw new ArgumentOutOfRangeException(nameof(c),"Latitude lies outside EPSG:3857 domain.");
            double lon=c.LongitudeDegrees*Math.PI/180d,lat=c.LatitudeDegrees*Math.PI/180d;
            return new ProjectedCoordinate(EarthRadiusMeters*lon,EarthRadiusMeters*Math.Log(Math.Tan(Math.PI/4d+lat/2d)));
        }
        public static Wgs84Coordinate Inverse(ProjectedCoordinate p)
        {
            double lon=p.X/EarthRadiusMeters*180d/Math.PI;
            double lat=(2d*Math.Atan(Math.Exp(p.Y/EarthRadiusMeters))-Math.PI/2d)*180d/Math.PI;
            return new Wgs84Coordinate(lat,lon);
        }
        public static double ScaleFactor(double latitudeDegrees)
        {
            if(double.IsNaN(latitudeDegrees)||double.IsInfinity(latitudeDegrees)||Math.Abs(latitudeDegrees)>MaximumLatitudeDegrees)throw new ArgumentOutOfRangeException(nameof(latitudeDegrees));
            return 1d/Math.Cos(latitudeDegrees*Math.PI/180d);
        }
    }
}
