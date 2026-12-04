## Banko Share 0.6.2: fare takılı olmayan bilgisayarda imleç görünür

Kurulu sürüm bu güncellemeyi kendiliğinden alır. Hemen almak için **Uygulama → Şimdi kontrol et** seçin.

### Değişiklikler

- **İmleç hep görünür:** Windows, fare takılı olmayan bir bilgisayarda imleci gizler; diğer bilgisayardan kontrol ederken imleç görünmüyordu. Banko Share artık bunu fark edince Windows'un **Fare Tuşları** erişilebilirlik özelliğini açar. Windows bunu fare sayar ve imleci gösterir. Deskflow ve Synergy de aynı yolu kullanır.
  - Özellik açık kalır; kapatmak, fare takılı olsa bile imleci görünmez bırakabiliyor.
  - Num Lock açıkken sayısal tuş takımı her zamanki gibi rakam yazar. Num Lock kapalıyken sayısal tuşlar imleci oynatır.
  - Şifre ve kilit ekranı bölümü de aynısını yapar.
- Kayıt, açılışta bu bilgisayarda fare olup olmadığını ve imlecin durumunu yazar.

Bu bir geliştirme önizlemesidir. Windows kod imzalama sertifikası henüz yoktur.