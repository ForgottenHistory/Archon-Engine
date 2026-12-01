using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Core.Characters;

namespace Tests.EditMode
{
    /// <summary>CharacterSystem: ids, the country index, roles held, role-scoped traits, and a save round trip.</summary>
    public class CharacterSystemTests
    {
        [Test]
        public void CreateFindAndCountryIndex()
        {
            var cs = new CharacterSystem();
            int a = cs.Create("a", 5), b = cs.Create("b"), c = cs.Create("c", 5);
            Assert.AreEqual(1, a);
            Assert.AreEqual(a, cs.Create("a", 7), "an existing key returns the same character");
            Assert.AreEqual(5, cs.Country(a));
            Assert.AreEqual(b, cs.Find("b"));
            Assert.AreEqual(0, cs.Find("zzz"));
            CollectionAssert.AreEqual(new[] { a, c }, cs.Of(5));
            cs.SetCountry(b, 5);
            CollectionAssert.AreEqual(new[] { a, b, c }, cs.Of(5), "kept in id order");
            cs.SetCountry(a, 6);
            CollectionAssert.AreEqual(new[] { b, c }, cs.Of(5));
        }

        [Test]
        public void RolesAndStatus()
        {
            var cs = new CharacterSystem();
            int leader = cs.Intern("leader"), general = cs.Intern("general");
            int a = cs.Create("a", 1), b = cs.Create("b", 1);
            cs.AddRole(a, leader);
            cs.AddRole(b, leader);
            cs.AddRole(b, general);
            Assert.AreEqual(0, cs.FirstActive(1, leader));
            cs.SetActive(b, leader, true);
            Assert.AreEqual(b, cs.FirstActive(1, leader));
            var list = new List<int>();
            cs.WithRole(1, leader, false, list);
            CollectionAssert.AreEqual(new[] { a, b }, list);
            cs.SetStatus(b, CharacterStatus.Retired);
            Assert.IsFalse(cs.IsActive(b, leader), "out of play holds no role");
            cs.SetActive(b, leader, true);
            Assert.IsFalse(cs.IsActive(b, leader), "a retired character can't take a role");
            cs.WithRole(1, leader, false, list);
            CollectionAssert.AreEqual(new[] { a }, list);
        }

        [Test]
        public void TraitsUnderRoles()
        {
            var cs = new CharacterSystem();
            int leader = cs.Intern("leader"), general = cs.Intern("general"), brave = cs.Intern("brave");
            int a = cs.Create("a");
            cs.AddRole(a, leader);
            cs.AddRole(a, general);
            cs.AddTrait(a, brave, leader);
            Assert.IsTrue(cs.HasTrait(a, brave));
            Assert.IsTrue(cs.HasTrait(a, brave, leader));
            Assert.IsFalse(cs.HasTrait(a, brave, general));
            cs.RemoveRole(a, leader);
            Assert.IsFalse(cs.HasTrait(a, brave), "a role's traits go with it");
        }

        [Test]
        public void SaveAndLoad()
        {
            var cs = new CharacterSystem();
            int leader = cs.Intern("leader"), flag = cs.Intern("f"), trait = cs.Intern("t");
            int a = cs.Create("a", 3);
            cs.SetActive(a, leader, true);
            cs.AddTrait(a, trait);
            cs.SetFlag(a, flag, true);
            int b = cs.Create("b", 3);
            cs.SetStatus(b, CharacterStatus.Dead);

            var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) cs.SaveState(w);
            stream.Position = 0;
            var loaded = new CharacterSystem();
            using (var r = new BinaryReader(stream)) loaded.LoadState(r);

            Assert.AreEqual(2, loaded.Count);
            Assert.AreEqual(a, loaded.Find("a"));
            Assert.AreEqual(leader, loaded.NameId("leader"));
            Assert.IsTrue(loaded.IsActive(a, leader));
            Assert.IsTrue(loaded.HasTrait(a, trait));
            Assert.IsTrue(loaded.HasFlag(a, flag));
            Assert.AreEqual(CharacterStatus.Dead, loaded.Status(b));
            CollectionAssert.AreEqual(new[] { a, b }, loaded.Of(3));
        }
    }
}
