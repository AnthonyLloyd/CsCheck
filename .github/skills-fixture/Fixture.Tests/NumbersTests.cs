namespace Fixture.Tests;

using NUnit.Framework;

public class NumbersTests
{
    [TestCase(5, 0, 10, 5)]
    [TestCase(-1, 0, 10, 0)]
    [TestCase(11, 0, 10, 10)]
    public void Clamp_Keeps_A_Value_In_Its_Range(int value, int low, int high, int expected) => Assert.That(Numbers.Clamp(value, low, high), Is.EqualTo(expected));

    [Test]
    public void Square_Of_Three_Is_Nine() => Assert.That(Numbers.Square(3), Is.EqualTo(9));

    [TestCase(99, true)]
    [TestCase(100, false)]
    public void UnderLimit_Is_True_Below_100(int value, bool expected) => Assert.That(Numbers.UnderLimit(value), Is.EqualTo(expected));

    [Test]
    public void Sum_Of_One_To_Four_Is_Ten() => Assert.That(Numbers.Sum(4), Is.EqualTo(10));

    [Test]
    public void Upto_Three_Is_One_Two_Three() => Assert.That(Numbers.Upto(3), Is.EqualTo(new[] { 1, 2, 3 }));

    [Test]
    public void Ready_Completes_In_Five_Seconds() => Assert.That(Numbers.Ready().Wait(TimeSpan.FromSeconds(5)), Is.True);
}
