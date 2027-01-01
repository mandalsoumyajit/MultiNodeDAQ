namespace MultiNodeDAQ.Simulator;

/// <summary>A machine with electric motors as one node hears it: lines at multiples of the motor frequency and around a carrier.</summary>
/// <param name="MotorHz">Motor frequency over the time of the simulation.</param>
/// <param name="Gain">Strength at the node over the same time. 1 is what a source with a typical direction gives at 10 m.</param>
public sealed record WidebandSource(Func<double,double> MotorHz,Func<double,double> Gain,double CarrierHz=23_450)
{
    private static readonly (double Order,double Amplitude)[] Motor=[(1,120),(2,60),(3,80),(5,400),(7,300),(11,150),(13,110)],Carrier=[(-7,70),(-5,110),(-1,500),(1,600),(5,130),(7,80)];
    public IEnumerable<(double Hz,double Amplitude)> Lines(double t)
    {
        double f=MotorHz(t),g=Gain(t);if(!(g>0))return [];
        return Motor.Where(l=>l.Order*f<10_900).Select(l=>(l.Order*f,g*l.Amplitude)).Concat(Carrier.Select(l=>(CarrierHz+l.Order*f,g*l.Amplitude)));
    }
}
/// <summary>A source on its way past nodes on the ground. Its near field falls as 1/r³ and depends on the direction, which changes slowly.</summary>
/// <param name="At">Position over time in m: x, y and height above the nodes.</param>
public sealed record WidebandFlight(Func<double,(double X,double Y,double Z)> At,Func<double,double> MotorHz,double TurnSeconds=17,double From=double.NegativeInfinity,double To=double.PositiveInfinity)
{
    public WidebandSource Heard(double x,double y,double sensitivity=1)=>new(MotorHz,t=>t<From || t>To?0:sensitivity*Field(x,y,t));
    /// <summary>Field of a magnetic dipole against the one at 10 m across its axis.</summary>
    private double Field(double x,double y,double t)
    {
        var (sx,sy,sz)=At(t);double turn=2*Math.PI*t/TurnSeconds,mx=.5*Math.Cos(turn),my=.5*Math.Sin(turn),mz=Math.Sqrt(.75);double dx=x-sx,dy=y-sy,dz=-sz,r=Math.Sqrt(dx*dx+dy*dy+dz*dz),along=(dx*mx+dy*my+dz*mz)/r;
        return Math.Sqrt(1+3*along*along)*Math.Pow(10/r,3);
    }
}
