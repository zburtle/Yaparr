// Starting list. Menus, meal periods and closures change often: check Disney's site before booking.
// Meals: B = breakfast, L = lunch, D = dinner.
const list = `
Magic Kingdom|Be Our Guest Restaurant|LD
Magic Kingdom|Cinderella's Royal Table|BLD
Magic Kingdom|The Crystal Palace|BLD
Magic Kingdom|Jungle Navigation Co. Skipper Canteen|LD
Magic Kingdom|Liberty Tree Tavern|LD
Magic Kingdom|The Plaza Restaurant|BLD
Magic Kingdom|Tony's Town Square Restaurant|LD
EPCOT|Akershus Royal Banquet Hall|BLD
EPCOT|Biergarten Restaurant|LD
EPCOT|Chefs de France|LD
EPCOT|Coral Reef Restaurant|LD
EPCOT|Garden Grill Restaurant|BLD
EPCOT|La Hacienda de San Angel|D
EPCOT|Le Cellier Steakhouse|LD
EPCOT|Monsieur Paul|D
EPCOT|Nine Dragons Restaurant|LD
EPCOT|Rose & Crown Dining Room|LD
EPCOT|San Angel Inn Restaurante|LD
EPCOT|Shiki-Sai: Sushi Izakaya|LD
EPCOT|Space 220|LD
EPCOT|Spice Road Table|LD
EPCOT|Takumi-Tei|D
EPCOT|Teppan Edo|LD
EPCOT|Tutto Italia Ristorante|LD
EPCOT|Via Napoli|LD
Hollywood Studios|50's Prime Time Café|LD
Hollywood Studios|The Hollywood Brown Derby|LD
Hollywood Studios|Hollywood & Vine|BLD
Hollywood Studios|Roundup Rodeo BBQ|LD
Hollywood Studios|Sci-Fi Dine-In Theater|LD
Hollywood Studios|Oga's Cantina|LD
Animal Kingdom|Tiffins Restaurant|LD
Animal Kingdom|Tusker House Restaurant|BLD
Animal Kingdom|Yak & Yeti Restaurant|LD
Animal Kingdom|Satu'li Canteen|LD
Resorts|'Ohana (Polynesian)|BD
Resorts|Kona Cafe (Polynesian)|BLD
Resorts|Chef Mickey's (Contemporary)|BLD
Resorts|California Grill (Contemporary)|D
Resorts|Steakhouse 71 (Contemporary)|BLD
Resorts|Narcoossee's (Grand Floridian)|D
Resorts|1900 Park Fare (Grand Floridian)|BD
Resorts|Grand Floridian Cafe|BLD
Resorts|Topolino's Terrace (Riviera)|BD
Resorts|Boma (Animal Kingdom Lodge)|BD
Resorts|Sanaa (Animal Kingdom Lodge)|LD
Resorts|Jiko (Animal Kingdom Lodge)|D
Resorts|Whispering Canyon Cafe (Wilderness Lodge)|BLD
Resorts|Geyser Point (Wilderness Lodge)|BLD
Resorts|Ale & Compass (Yacht Club)|BLD
Resorts|Yachtsman Steakhouse (Yacht Club)|D
Resorts|Cape May Cafe (Beach Club)|BD
Resorts|Trail's End (Fort Wilderness)|BLD
Resorts|Hoop-Dee-Doo Musical Revue|D
Disney Springs|The BOATHOUSE|LD
Disney Springs|Chef Art Smith's Homecomin'|LD
Disney Springs|The Edison|LD
Disney Springs|Frontera Cocina|LD
Disney Springs|Jaleo|LD
Disney Springs|Morimoto Asia|LD
Disney Springs|Raglan Road Irish Pub|LD
Disney Springs|Rainforest Cafe|LD
Disney Springs|T-REX|LD
Disney Springs|Wine Bar George|LD
Disney Springs|Wolfgang Puck Bar & Grill|LD
BoardWalk|Flying Fish|D
BoardWalk|Trattoria al Forno|BD
`;

const meals = { B: 'breakfast', L: 'lunch', D: 'dinner' };

export default list.trim().split('\n').map(line => {
  const [area, name, codes] = line.split('|');
  const id = name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  return { id, name, area, meals: [...codes].map(c => meals[c]) };
});
